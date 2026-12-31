#include "SpoutBridge.h"

#include <windows.h>
#include <timeapi.h>
#include <d3d11.h>
#include <d3dcompiler.h>
#include <dxgi.h>
#include <wrl/client.h>

#include <winrt/base.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>

#include "SpoutDX.h"

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <condition_variable>
#include <cstring>
#include <cwchar>
#include <exception>
#include <iterator>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

using Microsoft::WRL::ComPtr;
using namespace winrt::Windows::Graphics::Capture;
using namespace winrt::Windows::Graphics::DirectX;
using namespace winrt::Windows::Graphics::DirectX::Direct3D11;

namespace
{
    constexpr uint32_t kFrameBufferCount = 2;
    constexpr int32_t kDefaultTargetFps = 60;
    constexpr int32_t kMinOutputSize = 16;
    constexpr int32_t kMaxOutputSize = 7680;

    constexpr char kScaleShaderSource[] = R"(
Texture2D g_source : register(t0);
SamplerState g_sampler : register(s0);

struct VSOut
{
    float4 position : SV_POSITION;
    float2 uv : TEXCOORD0;
};

VSOut VS(uint id : SV_VertexID)
{
    VSOut output;
    float2 position;
    float2 uv;
    if (id == 0)
    {
        position = float2(-1.0, 1.0);
        uv = float2(0.0, 0.0);
    }
    else if (id == 1)
    {
        position = float2(1.0, 1.0);
        uv = float2(1.0, 0.0);
    }
    else if (id == 2)
    {
        position = float2(-1.0, -1.0);
        uv = float2(0.0, 1.0);
    }
    else if (id == 3)
    {
        position = float2(-1.0, -1.0);
        uv = float2(0.0, 1.0);
    }
    else if (id == 4)
    {
        position = float2(1.0, 1.0);
        uv = float2(1.0, 0.0);
    }
    else
    {
        position = float2(1.0, -1.0);
        uv = float2(1.0, 1.0);
    }
    output.position = float4(position, 0.0, 1.0);
    output.uv = uv;
    return output;
}

float4 PS(VSOut input) : SV_TARGET
{
    return g_source.Sample(g_sampler, input.uv);
}
)";

    // All sessions share one D3D11 device. The immediate context, the SpoutDX
    // instances and the shared textures are serialized through this mutex.
    std::mutex g_graphicsMutex;

    // std::condition_variable uses the system timer resolution for timed waits.
    // Without raising it to 1 ms, 60/120 fps pacing degenerates to ~64 fps.
    std::mutex g_timerMutex;
    int32_t g_timerRefCount = 0;

    void AcquireHighResolutionTimer()
    {
        std::lock_guard<std::mutex> lock(g_timerMutex);
        if (g_timerRefCount++ == 0)
        {
            ::timeBeginPeriod(1);
        }
    }

    void ReleaseHighResolutionTimer()
    {
        std::lock_guard<std::mutex> lock(g_timerMutex);
        if (g_timerRefCount > 0 && --g_timerRefCount == 0)
        {
            ::timeEndPeriod(1);
        }
    }

    // Offscreen frames are rendered by the UI thread into one shared CPU buffer
    // (synchronous begin/commit on that thread) and uploaded with UpdateSubresource.
    // A single buffer avoids one 3.5-4.7 MB staging texture per sender.
    std::vector<uint8_t> g_pixelFrameBuffer;

    std::string WideToUtf8(const wchar_t* text)
    {
        if (!text || !*text)
        {
            return {};
        }
        const int size = ::WideCharToMultiByte(CP_UTF8, 0, text, -1, nullptr, 0, nullptr, nullptr);
        if (size <= 1)
        {
            return {};
        }
        std::string result(static_cast<size_t>(size - 1), '\0');
        ::WideCharToMultiByte(CP_UTF8, 0, text, -1, result.data(), size, nullptr, nullptr);
        return result;
    }

    std::string HResultText(HRESULT hr)
    {
        wchar_t buffer[512]{};
        const DWORD length = ::FormatMessageW(
            FORMAT_MESSAGE_FROM_SYSTEM | FORMAT_MESSAGE_IGNORE_INSERTS,
            nullptr,
            static_cast<DWORD>(hr),
            0,
            buffer,
            static_cast<DWORD>(std::size(buffer)),
            nullptr);
        std::string text = length > 0 ? WideToUtf8(buffer) : std::string{};
        while (!text.empty() && (text.back() == '\r' || text.back() == '\n' || text.back() == ' '))
        {
            text.pop_back();
        }
        wchar_t code[32]{};
        swprintf_s(code, L"0x%08X", static_cast<unsigned int>(hr));
        if (!text.empty())
        {
            text += " ";
        }
        text += WideToUtf8(code);
        return text;
    }

    void CopyText(char* destination, size_t destinationSize, const std::string& source)
    {
        if (!destination || destinationSize == 0)
        {
            return;
        }
        const size_t length = (source.size() < destinationSize - 1) ? source.size() : destinationSize - 1;
        memcpy(destination, source.data(), length);
        destination[length] = '\0';
    }

    class SharedGraphics
    {
    public:
        static SharedGraphics& Instance()
        {
            static SharedGraphics instance;
            return instance;
        }

        bool Ensure(std::string& errorMessage, HRESULT& errorCode)
        {
            std::lock_guard<std::recursive_mutex> lock(m_mutex);
            if (m_device)
            {
                return true;
            }

            const D3D_FEATURE_LEVEL featureLevels[] = {
                D3D_FEATURE_LEVEL_11_0,
            };
            D3D_FEATURE_LEVEL selectedLevel{};
            HRESULT hr = ::D3D11CreateDevice(
                nullptr,
                D3D_DRIVER_TYPE_HARDWARE,
                nullptr,
                D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                featureLevels,
                static_cast<UINT>(std::size(featureLevels)),
                D3D11_SDK_VERSION,
                m_device.GetAddressOf(),
                &selectedLevel,
                nullptr);
            if (FAILED(hr))
            {
                errorCode = hr;
                errorMessage = "创建 Direct3D 11 设备失败: " + HResultText(hr);
                return false;
            }

            ComPtr<IDXGIDevice> dxgiDevice;
            hr = m_device.As(&dxgiDevice);
            if (FAILED(hr))
            {
                errorCode = hr;
                errorMessage = "获取 IDXGIDevice 失败: " + HResultText(hr);
                m_device.Reset();
                return false;
            }

            ComPtr<IDXGIAdapter> adapter;
            if (SUCCEEDED(dxgiDevice->GetAdapter(adapter.GetAddressOf())))
            {
                DXGI_ADAPTER_DESC description{};
                if (SUCCEEDED(adapter->GetDesc(&description)))
                {
                    m_adapterName = WideToUtf8(description.Description);
                }
            }

            winrt::com_ptr<IInspectable> inspectableDevice;
            hr = ::CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.Get(), inspectableDevice.put());
            if (FAILED(hr))
            {
                errorCode = hr;
                errorMessage = "创建 WinRT Direct3D 设备失败: " + HResultText(hr);
                m_device.Reset();
                return false;
            }
            m_winrtDevice = inspectableDevice.as<IDirect3DDevice>();
            m_winrtDeviceReady = true;
            return true;
        }

        ID3D11Device* Device()
        {
            return m_device.Get();
        }

        IDirect3DDevice WinrtDevice()
        {
            return m_winrtDevice;
        }

        bool EnsureWinrtDevice(std::string& errorMessage, HRESULT& errorCode)
        {
            std::lock_guard<std::recursive_mutex> lock(m_mutex);
            if (!Ensure(errorMessage, errorCode))
            {
                return false;
            }
            if (!m_winrtDeviceReady)
            {
                ComPtr<IDXGIDevice> dxgiDevice;
                HRESULT hr = m_device.As(&dxgiDevice);
                if (FAILED(hr))
                {
                    errorCode = hr;
                    errorMessage = "获取 IDXGIDevice 失败: " + HResultText(hr);
                    return false;
                }
                winrt::com_ptr<IInspectable> inspectableDevice;
                hr = ::CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.Get(), inspectableDevice.put());
                if (FAILED(hr))
                {
                    errorCode = hr;
                    errorMessage = "创建 WinRT Direct3D 设备失败: " + HResultText(hr);
                    return false;
                }
                m_winrtDevice = inspectableDevice.as<IDirect3DDevice>();
                m_winrtDeviceReady = true;
            }
            return true;
        }

        std::string AdapterName()
        {
            std::lock_guard<std::recursive_mutex> lock(m_mutex);
            return m_adapterName;
        }

        void AddUser()
        {
            std::lock_guard<std::recursive_mutex> lock(m_mutex);
            ++m_users;
        }

        void RemoveUser()
        {
            std::lock_guard<std::recursive_mutex> lock(m_mutex);
            if (m_users > 0 && --m_users == 0)
            {
                // Release the shared device when the last session ends so the
                // driver can reclaim WGC frame-pool allocations immediately.
                m_winrtDevice = nullptr;
                m_winrtDeviceReady = false;
                m_device.Reset();
                m_adapterName.clear();
            }
        }

    private:
        std::recursive_mutex m_mutex;
        int32_t m_users = 0;
        ComPtr<ID3D11Device> m_device;
        IDirect3DDevice m_winrtDevice{nullptr};
        bool m_winrtDeviceReady = false;
        std::string m_adapterName;
    };

    struct SharedGraphicsLease
    {
        SharedGraphicsLease()
        {
            SharedGraphics::Instance().AddUser();
        }

        ~SharedGraphicsLease()
        {
            SharedGraphics::Instance().RemoveUser();
        }

        SharedGraphicsLease(const SharedGraphicsLease&) = delete;
        SharedGraphicsLease& operator=(const SharedGraphicsLease&) = delete;
    };

    class BridgeSession
    {
    public:
        BridgeSession(std::string senderName, int32_t targetFps)
            : m_senderName(std::move(senderName)),
              m_targetFps(targetFps > 0 ? targetFps : kDefaultTargetFps)
        {
        }

        virtual ~BridgeSession()
        {
            Stop();
        }

        bool Start()
        {
            std::lock_guard<std::mutex> lock(m_joinMutex);
            if (m_worker.joinable())
            {
                return true;
            }
            AcquireHighResolutionTimer();
            try
            {
                m_worker = std::thread([this] { ThreadMain(); });
                m_timerPeriodHeld = true;
                return true;
            }
            catch (...)
            {
                ReleaseHighResolutionTimer();
                return false;
            }
        }

        void Stop()
        {
            {
                std::lock_guard<std::mutex> lock(m_cvMutex);
                m_stopRequested.store(true);
            }
            m_cv.notify_all();
            std::lock_guard<std::mutex> lock(m_joinMutex);
            if (m_worker.joinable())
            {
                m_worker.join();
            }
            if (m_timerPeriodHeld)
            {
                m_timerPeriodHeld = false;
                ReleaseHighResolutionTimer();
            }
        }

        virtual int32_t BeginPixelFrame(uint32_t, uint32_t, uint8_t**, uint32_t*)
        {
            return 0;
        }

        virtual int32_t CommitPixelFrame()
        {
            return 0;
        }

        virtual void AbortPixelFrame()
        {
        }

        void GetStatus(SpoutBridgeStatus* status)
        {
            if (!status)
            {
                return;
            }
            memset(status, 0, sizeof(*status));
            status->state = m_state.load();
            status->width = m_width.load();
            status->height = m_height.load();
            status->fps = m_measuredFps.load();
            status->error_code = m_lastErrorCode.load();
            std::lock_guard<std::mutex> lock(m_statusMutex);
            CopyText(status->sender_name, sizeof(status->sender_name), m_senderName);
            CopyText(status->adapter_name, sizeof(status->adapter_name), m_adapterName);
            CopyText(status->message, sizeof(status->message), m_message);
        }

        virtual void RequestStopFromWorker()
        {
            {
                std::lock_guard<std::mutex> lock(m_cvMutex);
                m_stopRequested.store(true);
            }
            m_cv.notify_all();
        }

    protected:
        virtual void ThreadMain() = 0;
        virtual void Teardown() = 0;

        void RecordFrameSent(std::chrono::steady_clock::time_point now, uint32_t width, uint32_t height)
        {
            ++m_fpsWindowFrames;
            const double elapsed = std::chrono::duration<double>(now - m_fpsWindowStart).count();
            if (elapsed >= 1.0)
            {
                m_measuredFps.store(static_cast<double>(m_fpsWindowFrames) / elapsed);
                m_fpsWindowStart = now;
                m_fpsWindowFrames = 0;
            }
            m_width.store(width);
            m_height.store(height);
            if (m_state.load() != SpoutBridgeState_Streaming)
            {
                SetState(SpoutBridgeState_Streaming, "正在发送");
            }
        }

        bool StopRequested() const
        {
            return m_stopRequested.load();
        }

        std::chrono::duration<double> FrameInterval() const
        {
            return std::chrono::duration<double>(1.0 / static_cast<double>(m_targetFps));
        }

        void SetAdapterName(const std::string& name)
        {
            std::lock_guard<std::mutex> lock(m_statusMutex);
            m_adapterName = name;
        }

        void SetState(int32_t state, const std::string& message)
        {
            m_state.store(state);
            std::lock_guard<std::mutex> lock(m_statusMutex);
            m_message = message;
        }

        void SetFault(HRESULT code, const std::string& message)
        {
            m_lastErrorCode.store(static_cast<int32_t>(code));
            m_state.store(SpoutBridgeState_Faulted);
            std::lock_guard<std::mutex> lock(m_statusMutex);
            m_message = message;
        }

        void UpdateAdapterFromShared()
        {
            std::string adapter;
            {
                std::lock_guard<std::mutex> lock(g_graphicsMutex);
                adapter = SharedGraphics::Instance().AdapterName();
            }
            if (!adapter.empty())
            {
                SetAdapterName(adapter);
            }
        }

        std::string m_senderName;
        int32_t m_targetFps;

        std::thread m_worker;
        std::mutex m_joinMutex;
        std::mutex m_cvMutex;
        bool m_timerPeriodHeld = false;
        std::condition_variable m_cv;
        std::atomic<bool> m_stopRequested{false};

        std::mutex m_statusMutex;
        std::string m_message;
        std::string m_adapterName;
        std::atomic<int32_t> m_state{SpoutBridgeState_Idle};
        std::atomic<int32_t> m_lastErrorCode{0};

        std::atomic<uint32_t> m_width{0};
        std::atomic<uint32_t> m_height{0};
        std::atomic<double> m_measuredFps{0.0};

        std::chrono::steady_clock::time_point m_fpsWindowStart = std::chrono::steady_clock::now();
        uint64_t m_fpsWindowFrames = 0;
    };

    class WgcSession final : public BridgeSession
    {
    public:
        WgcSession(
            std::string senderName,
            HWND hwnd,
            int32_t targetFps,
            uint32_t targetWidth,
            uint32_t targetHeight)
            : BridgeSession(std::move(senderName), targetFps),
              m_hwnd(hwnd),
              m_targetWidth(targetWidth),
              m_targetHeight(targetHeight)
        {
        }

    private:
        void ThreadMain() override
        {
            SharedGraphicsLease graphicsLease;
            bool apartmentInitialized = false;
            try
            {
                try
                {
                    winrt::init_apartment(winrt::apartment_type::multi_threaded);
                    apartmentInitialized = true;
                }
                catch (winrt::hresult_error const& error)
                {
                    if (error.code() != RPC_E_CHANGED_MODE)
                    {
                        SetFault(error.code(), "初始化 COM 线程失败: " + winrt::to_string(error.message()));
                        return;
                    }
                }

                SetState(SpoutBridgeState_Starting, "正在初始化 Direct3D 与窗口捕获");

                if (!GraphicsCaptureSession::IsSupported())
                {
                    SetState(SpoutBridgeState_Unsupported, "当前系统不支持 Windows Graphics Capture（需要 Windows 10 1803 及以上）");
                    return;
                }

                {
                    std::lock_guard<std::mutex> lock(g_graphicsMutex);
                    std::string error;
                    HRESULT code = E_FAIL;
                    if (!SharedGraphics::Instance().EnsureWinrtDevice(error, code))
                    {
                        SetFault(code, error);
                        return;
                    }
                    m_device = SharedGraphics::Instance().Device();
                    m_winrtDevice = SharedGraphics::Instance().WinrtDevice();
                    m_device->GetImmediateContext(m_context.GetAddressOf());
                }
                UpdateAdapterFromShared();
                SetState(SpoutBridgeState_Starting, "正在为窗口创建 GraphicsCaptureItem");

                auto interop = winrt::get_activation_factory<GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
                GraphicsCaptureItem item{nullptr};
                HRESULT hr = interop->CreateForWindow(
                    m_hwnd,
                    winrt::guid_of<GraphicsCaptureItem>(),
                    winrt::put_abi(item));
                if (FAILED(hr))
                {
                    SetFault(hr, "无法为窗口创建 GraphicsCaptureItem: " + HResultText(hr));
                    return;
                }

                const auto size = item.Size();
                if (size.Width <= 0 || size.Height <= 0)
                {
                    SetFault(E_FAIL, "窗口初始尺寸无效");
                    return;
                }

                constexpr auto format = DirectXPixelFormat::B8G8R8A8UIntNormalized;
                m_framePool = Direct3D11CaptureFramePool::CreateFreeThreaded(
                    m_winrtDevice,
                    format,
                    kFrameBufferCount,
                    size);
                m_poolWidth = static_cast<uint32_t>(size.Width);
                m_poolHeight = static_cast<uint32_t>(size.Height);

                m_session = m_framePool.CreateCaptureSession(item);
                try
                {
                    m_session.IsCursorCaptureEnabled(false);
                }
                catch (...)
                {
                }
                try
                {
                    m_session.IsBorderRequired(false);
                }
                catch (...)
                {
                }

                {
                    std::lock_guard<std::mutex> lock(g_graphicsMutex);
                    m_sender = std::make_unique<spoutDX>();
                    if (!m_sender->OpenDirectX11(m_device.Get()))
                    {
                        SetFault(E_FAIL, "SpoutDX::OpenDirectX11 失败");
                        m_sender.reset();
                        return;
                    }
                    if (!m_sender->SetSenderName(m_senderName.c_str()))
                    {
                        SetFault(E_FAIL, "SpoutDX::SetSenderName 失败（名称可能无效或已被占用）");
                        m_sender->CloseDirectX11();
                        m_sender.reset();
                        return;
                    }
                    m_sender->SetSenderFormat(DXGI_FORMAT_B8G8R8A8_UNORM);
                }

                m_frameArrivedToken = m_framePool.FrameArrived(
                    [this](Direct3D11CaptureFramePool const& pool, winrt::Windows::Foundation::IInspectable const&)
                    {
                        OnFrame(pool);
                    });
                m_frameArrivedAttached = true;
                m_session.StartCapture();

                {
                    using Clock = std::chrono::steady_clock;
                    const auto interval = std::chrono::duration_cast<Clock::duration>(
                        std::chrono::duration<double>(1.0 / static_cast<double>(m_targetFps > 0 ? m_targetFps : 60)));
                    auto nextSend = Clock::now() + interval;
                    std::unique_lock<std::mutex> lock(m_cvMutex);
                    while (!m_stopRequested.load())
                    {
                        lock.unlock();

                        ComPtr<ID3D11Texture2D> texture;
                        uint32_t frameWidth = 0;
                        uint32_t frameHeight = 0;
                        bool hasFrame = false;
                        {
                            std::lock_guard<std::mutex> frameLock(m_frameMutex);
                            if (m_latestTexture)
                            {
                                texture = m_latestTexture;
                                frameWidth = m_latestWidth;
                                frameHeight = m_latestHeight;
                                hasFrame = true;
                            }
                        }

                        if (hasFrame && m_sender)
                        {
                            bool sent = false;
                            {
                                std::lock_guard<std::mutex> graphicsLock(g_graphicsMutex);
                                sent = m_sender->SendTexture(texture.Get());
                            }
                            if (!sent)
                            {
                                ++m_consecutiveFailures;
                                if (m_consecutiveFailures >= 30)
                                {
                                    SetFault(E_FAIL, "SpoutDX::SendTexture 连续失败");
                                    RequestStopFromWorker();
                                }
                            }
                            else
                            {
                                m_consecutiveFailures = 0;
                                RecordFrameSent(Clock::now(), frameWidth, frameHeight);
                            }
                        }

                        lock.lock();
                        if (m_stopRequested.load())
                        {
                            break;
                        }
                        if (m_cv.wait_until(lock, nextSend, [this] { return m_stopRequested.load(); }))
                        {
                            break;
                        }
                        nextSend += interval;
                        if (nextSend < Clock::now())
                        {
                            nextSend = Clock::now() + interval;
                        }
                    }
                }

                Teardown();
                SetState(SpoutBridgeState_Stopped, "已停止");
            }
            catch (winrt::hresult_error const& error)
            {
                SetFault(error.code(), "捕获线程异常: " + winrt::to_string(error.message()));
                Teardown();
            }
            catch (std::exception const& error)
            {
                SetFault(E_FAIL, std::string("捕获线程异常: ") + error.what());
                Teardown();
            }
            catch (...)
            {
                SetFault(E_FAIL, "捕获线程发生未知异常");
                Teardown();
            }

            if (apartmentInitialized)
            {
                try
                {
                    winrt::uninit_apartment();
                }
                catch (...)
                {
                }
            }
        }

        bool EnsureScaleResources()
        {
            if (m_scaleVertexShader && m_scalePixelShader && m_scaleSampler && m_latestTexture && m_scaleRtv)
            {
                return true;
            }
            if (!m_device || m_targetWidth == 0 || m_targetHeight == 0)
            {
                return false;
            }

            ComPtr<ID3DBlob> vertexBlob;
            ComPtr<ID3DBlob> pixelBlob;
            HRESULT hr = ::D3DCompile(
                kScaleShaderSource,
                sizeof(kScaleShaderSource) - 1,
                nullptr,
                nullptr,
                nullptr,
                "VS",
                "vs_5_0",
                0,
                0,
                vertexBlob.GetAddressOf(),
                nullptr);
            if (FAILED(hr))
            {
                SetFault(hr, "编译窗口捕获缩放顶点着色器失败: " + HResultText(hr));
                return false;
            }
            hr = ::D3DCompile(
                kScaleShaderSource,
                sizeof(kScaleShaderSource) - 1,
                nullptr,
                nullptr,
                nullptr,
                "PS",
                "ps_5_0",
                0,
                0,
                pixelBlob.GetAddressOf(),
                nullptr);
            if (FAILED(hr))
            {
                SetFault(hr, "编译窗口捕获缩放像素着色器失败: " + HResultText(hr));
                return false;
            }

            hr = m_device->CreateVertexShader(
                vertexBlob->GetBufferPointer(),
                vertexBlob->GetBufferSize(),
                nullptr,
                m_scaleVertexShader.GetAddressOf());
            if (FAILED(hr))
            {
                SetFault(hr, "创建窗口捕获缩放顶点着色器失败: " + HResultText(hr));
                return false;
            }
            hr = m_device->CreatePixelShader(
                pixelBlob->GetBufferPointer(),
                pixelBlob->GetBufferSize(),
                nullptr,
                m_scalePixelShader.GetAddressOf());
            if (FAILED(hr))
            {
                SetFault(hr, "创建窗口捕获缩放像素着色器失败: " + HResultText(hr));
                return false;
            }

            D3D11_SAMPLER_DESC samplerDesc{};
            samplerDesc.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR;
            samplerDesc.AddressU = D3D11_TEXTURE_ADDRESS_CLAMP;
            samplerDesc.AddressV = D3D11_TEXTURE_ADDRESS_CLAMP;
            samplerDesc.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
            samplerDesc.ComparisonFunc = D3D11_COMPARISON_NEVER;
            samplerDesc.MaxLOD = D3D11_FLOAT32_MAX;
            hr = m_device->CreateSamplerState(&samplerDesc, m_scaleSampler.GetAddressOf());
            if (FAILED(hr))
            {
                SetFault(hr, "创建窗口捕获缩放采样器失败: " + HResultText(hr));
                return false;
            }

            D3D11_TEXTURE2D_DESC targetDesc{};
            targetDesc.Width = m_targetWidth;
            targetDesc.Height = m_targetHeight;
            targetDesc.MipLevels = 1;
            targetDesc.ArraySize = 1;
            targetDesc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            targetDesc.SampleDesc.Count = 1;
            targetDesc.Usage = D3D11_USAGE_DEFAULT;
            targetDesc.BindFlags = D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_RENDER_TARGET;
            hr = m_device->CreateTexture2D(&targetDesc, nullptr, m_latestTexture.GetAddressOf());
            if (FAILED(hr))
            {
                SetFault(hr, "创建窗口捕获目标纹理失败: " + HResultText(hr));
                return false;
            }
            hr = m_device->CreateRenderTargetView(
                m_latestTexture.Get(),
                nullptr,
                m_scaleRtv.GetAddressOf());
            if (FAILED(hr))
            {
                SetFault(hr, "创建窗口捕获渲染目标视图失败: " + HResultText(hr));
                return false;
            }

            m_latestWidth = m_targetWidth;
            m_latestHeight = m_targetHeight;
            return true;
        }

        void OnFrame(Direct3D11CaptureFramePool const& pool)
        {
            std::lock_guard<std::mutex> frameLock(m_frameMutex);
            if (m_stopRequested.load())
            {
                return;
            }

            try
            {
                Direct3D11CaptureFrame frame = pool.TryGetNextFrame();
                if (!frame)
                {
                    return;
                }

                const auto contentSize = frame.ContentSize();
                if (contentSize.Width <= 0 || contentSize.Height <= 0)
                {
                    frame.Close();
                    return;
                }

                if (static_cast<uint32_t>(contentSize.Width) != m_poolWidth ||
                    static_cast<uint32_t>(contentSize.Height) != m_poolHeight)
                {
                    m_sourceViewCache.clear();
                    pool.Recreate(
                        m_winrtDevice,
                        DirectXPixelFormat::B8G8R8A8UIntNormalized,
                        kFrameBufferCount,
                        contentSize);
                    m_poolWidth = static_cast<uint32_t>(contentSize.Width);
                    m_poolHeight = static_cast<uint32_t>(contentSize.Height);
                }

                auto access = frame.Surface().as<Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
                ComPtr<ID3D11Texture2D> texture;
                winrt::check_hresult(access->GetInterface(IID_PPV_ARGS(texture.GetAddressOf())));

                if (!m_sender)
                {
                    frame.Close();
                    return;
                }

                D3D11_TEXTURE2D_DESC textureDesc{};
                texture->GetDesc(&textureDesc);
                if (textureDesc.Width == 0 || textureDesc.Height == 0)
                {
                    frame.Close();
                    return;
                }

                // 输入尺寸与目标输出尺寸一致时无需缩放，直接把捕获纹理作为发送源，
                // 避免一次全屏 Clear + Draw 与目标纹理拷贝。
                if (textureDesc.Width == m_targetWidth && textureDesc.Height == m_targetHeight)
                {
                    m_latestTexture = texture;
                    m_latestWidth = textureDesc.Width;
                    m_latestHeight = textureDesc.Height;
                    frame.Close();
                    return;
                }

                if (!EnsureScaleResources())
                {
                    frame.Close();
                    RequestStopFromWorker();
                    return;
                }

                ComPtr<ID3D11ShaderResourceView> sourceView;
                for (const auto& entry : m_sourceViewCache)
                {
                    if (entry.texture.Get() == texture.Get())
                    {
                        sourceView = entry.view;
                        break;
                    }
                }
                if (!sourceView)
                {
                    winrt::check_hresult(m_device->CreateShaderResourceView(
                        texture.Get(),
                        nullptr,
                        sourceView.GetAddressOf()));
                    if (m_sourceViewCache.size() >= 4)
                    {
                        m_sourceViewCache.erase(m_sourceViewCache.begin());
                    }
                    m_sourceViewCache.push_back(SourceViewEntry{texture, sourceView});
                }

                const float scale = std::min(
                    static_cast<float>(m_targetWidth) / static_cast<float>(textureDesc.Width),
                    static_cast<float>(m_targetHeight) / static_cast<float>(textureDesc.Height));
                const uint32_t fittedWidth = static_cast<uint32_t>(std::max(
                    1L,
                    std::lround(static_cast<double>(textureDesc.Width) * scale)));
                const uint32_t fittedHeight = static_cast<uint32_t>(std::max(
                    1L,
                    std::lround(static_cast<double>(textureDesc.Height) * scale)));
                const uint32_t contentWidth = std::min(fittedWidth, m_targetWidth);
                const uint32_t contentHeight = std::min(fittedHeight, m_targetHeight);

                D3D11_VIEWPORT viewport{};
                viewport.TopLeftX = static_cast<float>(m_targetWidth - contentWidth) / 2.0f;
                viewport.TopLeftY = static_cast<float>(m_targetHeight - contentHeight) / 2.0f;
                viewport.Width = static_cast<float>(contentWidth);
                viewport.Height = static_cast<float>(contentHeight);
                viewport.MinDepth = 0.0f;
                viewport.MaxDepth = 1.0f;

                {
                    std::lock_guard<std::mutex> graphicsLock(g_graphicsMutex);
                    if (contentWidth < m_targetWidth || contentHeight < m_targetHeight)
                    {
                        const float clearColor[4] = {0.0f, 0.0f, 0.0f, 1.0f};
                        m_context->ClearRenderTargetView(m_scaleRtv.Get(), clearColor);
                    }
                    ID3D11RenderTargetView* renderTarget = m_scaleRtv.Get();
                    m_context->OMSetRenderTargets(1, &renderTarget, nullptr);
                    m_context->RSSetViewports(1, &viewport);
                    m_context->VSSetShader(m_scaleVertexShader.Get(), nullptr, 0);
                    ID3D11PixelShader* pixelShader = m_scalePixelShader.Get();
                    m_context->PSSetShader(pixelShader, nullptr, 0);
                    ID3D11SamplerState* sampler = m_scaleSampler.Get();
                    m_context->PSSetSamplers(0, 1, &sampler);
                    ID3D11ShaderResourceView* source = sourceView.Get();
                    m_context->PSSetShaderResources(0, 1, &source);
                    m_context->IASetInputLayout(nullptr);
                    m_context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
                    m_context->Draw(6, 0);
                    ID3D11ShaderResourceView* nullSource = nullptr;
                    m_context->PSSetShaderResources(0, 1, &nullSource);
                    ID3D11RenderTargetView* nullTarget = nullptr;
                    m_context->OMSetRenderTargets(1, &nullTarget, nullptr);
                }
                m_latestWidth = m_targetWidth;
                m_latestHeight = m_targetHeight;
                frame.Close();
            }
            catch (winrt::hresult_error const& error)
            {
                SetFault(error.code(), "处理捕获帧失败: " + winrt::to_string(error.message()));
                RequestStopFromWorker();
            }
            catch (std::exception const& error)
            {
                SetFault(E_FAIL, std::string("处理捕获帧失败: ") + error.what());
                RequestStopFromWorker();
            }
            catch (...)
            {
                SetFault(E_FAIL, "处理捕获帧失败");
                RequestStopFromWorker();
            }
        }

        void Teardown() override
        {
            if (m_framePool)
            {
                if (m_frameArrivedAttached)
                {
                    try
                    {
                        m_framePool.FrameArrived(m_frameArrivedToken);
                    }
                    catch (...)
                    {
                    }
                    m_frameArrivedAttached = false;
                }
            }

            {
                // Wait for an in-flight FrameArrived callback before closing the
                // capture objects and releasing the Spout sender it may be using.
                std::lock_guard<std::mutex> frameLock(m_frameMutex);
                try
                {
                    if (m_session)
                    {
                        m_session.Close();
                    }
                }
                catch (...)
                {
                }
                try
                {
                    if (m_framePool)
                    {
                        m_framePool.Close();
                    }
                }
                catch (...)
                {
                }
                if (m_sender)
                {
                    std::lock_guard<std::mutex> lock(g_graphicsMutex);
                    try
                    {
                        m_sender->ReleaseSender();
                    }
                    catch (...)
                    {
                    }
                    try
                    {
                        m_sender->CloseDirectX11();
                    }
                    catch (...)
                    {
                    }
                    m_sender.reset();
                }
                m_session = nullptr;
                m_framePool = nullptr;
                m_latestTexture.Reset();
                m_scaleRtv.Reset();
                m_sourceViewCache.clear();
                m_context.Reset();
                m_scaleVertexShader.Reset();
                m_scalePixelShader.Reset();
                m_scaleSampler.Reset();
            }

            m_winrtDevice = nullptr;
            m_device.Reset();
        }

        HWND m_hwnd;
        ComPtr<ID3D11Device> m_device;
        IDirect3DDevice m_winrtDevice{nullptr};
        Direct3D11CaptureFramePool m_framePool{nullptr};
        GraphicsCaptureSession m_session{nullptr};
        winrt::event_token m_frameArrivedToken{};
        bool m_frameArrivedAttached = false;
        uint32_t m_poolWidth = 0;
        uint32_t m_poolHeight = 0;
        uint32_t m_targetWidth = 0;
        uint32_t m_targetHeight = 0;
        struct SourceViewEntry
        {
            ComPtr<ID3D11Texture2D> texture;
            ComPtr<ID3D11ShaderResourceView> view;
        };
        ComPtr<ID3D11DeviceContext> m_context;
        std::vector<SourceViewEntry> m_sourceViewCache;
        ComPtr<ID3D11Texture2D> m_latestTexture;
        ComPtr<ID3D11RenderTargetView> m_scaleRtv;
        ComPtr<ID3D11VertexShader> m_scaleVertexShader;
        ComPtr<ID3D11PixelShader> m_scalePixelShader;
        ComPtr<ID3D11SamplerState> m_scaleSampler;
        uint32_t m_latestWidth = 0;
        uint32_t m_latestHeight = 0;
        std::unique_ptr<spoutDX> m_sender;
        std::mutex m_frameMutex;
        uint32_t m_consecutiveFailures = 0;
    };

    class PixelSession final : public BridgeSession
    {
    public:
        PixelSession(std::string senderName, int32_t targetFps)
            : BridgeSession(std::move(senderName), targetFps)
        {
        }

        ~PixelSession() override
        {
            Stop();
        }

        int32_t BeginPixelFrame(uint32_t width, uint32_t height, uint8_t** data, uint32_t* stride) override
        {
            if (!data || !stride || width == 0 || height == 0)
            {
                return 0;
            }
            *data = nullptr;
            *stride = 0;
            if (StopRequested())
            {
                return 0;
            }

            const uint32_t rowStride = width * 4;
            const size_t byteCount = static_cast<size_t>(rowStride) * height;
            if (g_pixelFrameBuffer.size() < byteCount)
            {
                try
                {
                    g_pixelFrameBuffer.resize(byteCount);
                }
                catch (...)
                {
                    SetFault(E_OUTOFMEMORY, "分配离屏帧缓冲区失败");
                    return 0;
                }
            }

            m_pendingWidth = width;
            m_pendingHeight = height;
            m_pendingStride = rowStride;
            *data = g_pixelFrameBuffer.data();
            *stride = rowStride;
            return 1;
        }

        int32_t CommitPixelFrame() override
        {
            if (StopRequested())
            {
                return 0;
            }

            // Do not block the UI thread behind another sender's SendTexture call.
            // If the shared graphics lock is busy, drop this submission; the managed
            // service keeps the window dirty and retries on its next tick.
            std::unique_lock<std::mutex> graphicsLock(g_graphicsMutex, std::try_to_lock);
            if (!graphicsLock.owns_lock())
            {
                return 2;
            }
            if (m_pendingWidth == 0 || m_pendingHeight == 0 || m_pendingStride == 0)
            {
                return 0;
            }
            const size_t requiredBytes = static_cast<size_t>(m_pendingStride) * m_pendingHeight;
            if (g_pixelFrameBuffer.size() < requiredBytes)
            {
                return 0;
            }

            std::string error;
            HRESULT code = E_FAIL;
            if (!SharedGraphics::Instance().Ensure(error, code))
            {
                SetFault(code, error);
                RequestStopFromWorker();
                return 0;
            }
            auto* device = SharedGraphics::Instance().Device();
            if (!device || !EnsureTextures(device, m_pendingWidth, m_pendingHeight))
            {
                return 0;
            }
            ID3D11DeviceContext* context = GetContext(device);
            if (!context)
            {
                return 0;
            }
            context->UpdateSubresource(
                m_texture.Get(),
                0,
                nullptr,
                g_pixelFrameBuffer.data(),
                m_pendingStride,
                0);
            context->Release();
            m_textureWidth = m_pendingWidth;
            m_textureHeight = m_pendingHeight;
            m_pendingWidth = 0;
            m_pendingHeight = 0;
            m_pendingStride = 0;
            ++m_frameVersion;
            graphicsLock.unlock();

            {
                std::lock_guard<std::mutex> lock(m_cvMutex);
                m_hasFrame.store(true, std::memory_order_release);
            }
            m_cv.notify_all();
            return 1;
        }

        void AbortPixelFrame() override
        {
            m_pendingWidth = 0;
            m_pendingHeight = 0;
            m_pendingStride = 0;
        }

    private:
        static ID3D11DeviceContext* GetContext(ID3D11Device* device)
        {
            if (!device)
            {
                return nullptr;
            }
            ID3D11DeviceContext* context = nullptr;
            device->GetImmediateContext(&context);
            return context;
        }

        bool EnsureTextures(ID3D11Device* device, uint32_t width, uint32_t height)
        {
            if (m_texture && m_textureWidth == width && m_textureHeight == height)
            {
                return true;
            }

            D3D11_TEXTURE2D_DESC textureDesc{};
            textureDesc.Width = width;
            textureDesc.Height = height;
            textureDesc.MipLevels = 1;
            textureDesc.ArraySize = 1;
            textureDesc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
            textureDesc.SampleDesc.Count = 1;
            textureDesc.Usage = D3D11_USAGE_DEFAULT;
            textureDesc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
            ComPtr<ID3D11Texture2D> texture;
            HRESULT hr = device->CreateTexture2D(&textureDesc, nullptr, texture.GetAddressOf());
            if (FAILED(hr))
            {
                SetFault(hr, "创建离屏发送纹理失败: " + HResultText(hr));
                return false;
            }

            m_texture = texture;
            m_textureWidth = width;
            m_textureHeight = height;
            return true;
        }

        void ThreadMain() override
        {
            SharedGraphicsLease graphicsLease;
            try
            {
                SetState(SpoutBridgeState_Starting, "正在初始化离屏 Spout 发送器");
                {
                    std::lock_guard<std::mutex> lock(g_graphicsMutex);
                    std::string error;
                    HRESULT code = E_FAIL;
                    if (!SharedGraphics::Instance().Ensure(error, code))
                    {
                        SetFault(code, error);
                        return;
                    }
                    m_sender = std::make_unique<spoutDX>();
                    if (!m_sender->OpenDirectX11(SharedGraphics::Instance().Device()))
                    {
                        SetFault(E_FAIL, "SpoutDX::OpenDirectX11 失败");
                        m_sender.reset();
                        return;
                    }
                    if (!m_sender->SetSenderName(m_senderName.c_str()))
                    {
                        SetFault(E_FAIL, "SpoutDX::SetSenderName 失败（名称可能无效或已被占用）");
                        m_sender->CloseDirectX11();
                        m_sender.reset();
                        return;
                    }
                    m_sender->SetSenderFormat(DXGI_FORMAT_B8G8R8A8_UNORM);
                }
                UpdateAdapterFromShared();
                SetState(SpoutBridgeState_Starting, "等待首帧");

                const auto interval = std::chrono::duration_cast<std::chrono::steady_clock::duration>(FrameInterval());
                auto nextSend = std::chrono::steady_clock::now();
                while (!StopRequested())
                {
                    {
                        std::unique_lock<std::mutex> lock(m_cvMutex);
                        m_cv.wait(lock, [this]
                        {
                            return m_stopRequested.load() || m_hasFrame.load(std::memory_order_acquire);
                        });
                    }
                    if (StopRequested())
                    {
                        break;
                    }

                    auto now = std::chrono::steady_clock::now();
                    if (now < nextSend)
                    {
                        std::unique_lock<std::mutex> lock(m_cvMutex);
                        m_cv.wait_until(lock, nextSend, [this] { return m_stopRequested.load(); });
                        if (StopRequested())
                        {
                            break;
                        }
                    }

                    now = std::chrono::steady_clock::now();
                    bool sent = false;
                    uint32_t sentWidth = 0;
                    uint32_t sentHeight = 0;
                    {
                        std::lock_guard<std::mutex> lock(g_graphicsMutex);
                        if (m_hasFrame.load(std::memory_order_acquire) && m_texture && m_sender)
                        {
                            sentWidth = m_textureWidth;
                            sentHeight = m_textureHeight;
                            sent = m_sender->SendTexture(m_texture.Get());
                        }
                    }

                    if (sent)
                    {
                        RecordFrameSent(now, sentWidth, sentHeight);
                        m_consecutiveFailures.store(0);
                    }
                    else
                    {
                        const uint32_t failures = m_consecutiveFailures.fetch_add(1) + 1;
                        if (failures >= 300)
                        {
                            SetFault(E_FAIL, "离屏 SpoutDX::SendTexture 连续失败");
                            RequestStopFromWorker();
                        }
                    }
                    // Advance from the previous deadline instead of from "now" so that
                    // timer wake-up overshoot and Upload/SendTexture cost are absorbed
                    // across frames. If the sender fell behind by a whole interval
                    // (e.g. a stalled receiver), restart pacing instead of bursting.
                    nextSend += interval;
                    if (nextSend <= now)
                    {
                        nextSend = now + interval;
                    }
                }

                Teardown();
                SetState(SpoutBridgeState_Stopped, "已停止");
            }
            catch (std::exception const& error)
            {
                SetFault(E_FAIL, std::string("离屏发送线程异常: ") + error.what());
                Teardown();
            }
            catch (...)
            {
                SetFault(E_FAIL, "离屏发送线程发生未知异常");
                Teardown();
            }
        }

        void Teardown() override
        {
            {
                std::lock_guard<std::mutex> lock(g_graphicsMutex);
                m_texture.Reset();
                if (m_sender)
                {
                    try
                    {
                        m_sender->ReleaseSender();
                    }
                    catch (...)
                    {
                    }
                    try
                    {
                        m_sender->CloseDirectX11();
                    }
                    catch (...)
                    {
                    }
                    m_sender.reset();
                }
            }
        }

        uint32_t m_pendingWidth = 0;
        uint32_t m_pendingHeight = 0;
        uint32_t m_pendingStride = 0;
        ComPtr<ID3D11Texture2D> m_texture;
        uint32_t m_textureWidth = 0;
        uint32_t m_textureHeight = 0;
        std::atomic<uint32_t> m_frameVersion{0};
        std::atomic<uint32_t> m_consecutiveFailures{0};
        std::atomic<bool> m_hasFrame{false};
        std::unique_ptr<spoutDX> m_sender;
    };
}

extern "C"
{
    __declspec(dllexport) void* __cdecl SpoutBridge_Create(
        const char* sender_name,
        void* hwnd,
        int32_t target_fps,
        int32_t target_width,
        int32_t target_height)
    {
        if (!sender_name || !*sender_name || !hwnd || !::IsWindow(static_cast<HWND>(hwnd)) ||
            target_width < kMinOutputSize || target_width > kMaxOutputSize ||
            target_height < kMinOutputSize || target_height > kMaxOutputSize)
        {
            return nullptr;
        }
        try
        {
            auto session = std::make_unique<WgcSession>(
                std::string(sender_name),
                static_cast<HWND>(hwnd),
                target_fps,
                static_cast<uint32_t>(target_width),
                static_cast<uint32_t>(target_height));
            if (!session->Start())
            {
                return nullptr;
            }
            return session.release();
        }
        catch (...)
        {
            return nullptr;
        }
    }

    __declspec(dllexport) void* __cdecl SpoutBridge_CreateOffscreen(const char* sender_name, int32_t target_fps)
    {
        if (!sender_name || !*sender_name)
        {
            return nullptr;
        }
        try
        {
            auto session = std::make_unique<PixelSession>(std::string(sender_name), target_fps);
            if (!session->Start())
            {
                return nullptr;
            }
            return session.release();
        }
        catch (...)
        {
            return nullptr;
        }
    }

    __declspec(dllexport) int32_t __cdecl SpoutBridge_BeginPixelFrame(
        void* handle,
        uint32_t width,
        uint32_t height,
        uint8_t** data,
        uint32_t* stride)
    {
        if (!handle || !data || !stride)
        {
            return 0;
        }
        try
        {
            return static_cast<BridgeSession*>(handle)->BeginPixelFrame(width, height, data, stride);
        }
        catch (...)
        {
            return 0;
        }
    }

    __declspec(dllexport) int32_t __cdecl SpoutBridge_CommitPixelFrame(void* handle)
    {
        if (!handle)
        {
            return 0;
        }
        try
        {
            return static_cast<BridgeSession*>(handle)->CommitPixelFrame();
        }
        catch (...)
        {
            return 0;
        }
    }

    __declspec(dllexport) void __cdecl SpoutBridge_AbortPixelFrame(void* handle)
    {
        if (!handle)
        {
            return;
        }
        try
        {
            static_cast<BridgeSession*>(handle)->AbortPixelFrame();
        }
        catch (...)
        {
        }
    }

    __declspec(dllexport) void __cdecl SpoutBridge_Stop(void* handle)
    {
        if (!handle)
        {
            return;
        }
        try
        {
            static_cast<BridgeSession*>(handle)->Stop();
        }
        catch (...)
        {
        }
    }

    __declspec(dllexport) void __cdecl SpoutBridge_Destroy(void* handle)
    {
        if (!handle)
        {
            return;
        }
        try
        {
            auto* session = static_cast<BridgeSession*>(handle);
            session->Stop();
            delete session;
        }
        catch (...)
        {
        }
    }

    __declspec(dllexport) int32_t __cdecl SpoutBridge_GetStatus(void* handle, SpoutBridgeStatus* status)
    {
        if (!handle || !status)
        {
            return 0;
        }
        try
        {
            static_cast<BridgeSession*>(handle)->GetStatus(status);
            return 1;
        }
        catch (...)
        {
            return 0;
        }
    }
}
