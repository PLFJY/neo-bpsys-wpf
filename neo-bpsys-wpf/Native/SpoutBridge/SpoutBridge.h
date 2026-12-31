#pragma once

#include <stdint.h>

#ifdef __cplusplus
extern "C"
{
#endif

#define SPOUT_BRIDGE_NAME_LENGTH 256
#define SPOUT_BRIDGE_MESSAGE_LENGTH 512

    enum SpoutBridgeState : int32_t
    {
        SpoutBridgeState_Idle = 0,
        SpoutBridgeState_Starting = 1,
        SpoutBridgeState_Streaming = 2,
        SpoutBridgeState_Stopped = 3,
        SpoutBridgeState_Faulted = 4,
        SpoutBridgeState_Unsupported = 5,
    };

    typedef struct SpoutBridgeStatus
    {
        int32_t state;
        int32_t error_code;
        uint32_t width;
        uint32_t height;
        double fps;
        char sender_name[SPOUT_BRIDGE_NAME_LENGTH];
        char adapter_name[SPOUT_BRIDGE_NAME_LENGTH];
        char message[SPOUT_BRIDGE_MESSAGE_LENGTH];
    } SpoutBridgeStatus;

    __declspec(dllexport) void* __cdecl SpoutBridge_Create(
        const char* sender_name,
        void* hwnd,
        int32_t target_fps,
        int32_t target_width,
        int32_t target_height);

    __declspec(dllexport) void* __cdecl SpoutBridge_CreateOffscreen(const char* sender_name, int32_t target_fps);

    __declspec(dllexport) int32_t __cdecl SpoutBridge_BeginPixelFrame(
        void* handle,
        uint32_t width,
        uint32_t height,
        uint8_t** data,
        uint32_t* stride);

    __declspec(dllexport) int32_t __cdecl SpoutBridge_CommitPixelFrame(void* handle);

    __declspec(dllexport) void __cdecl SpoutBridge_AbortPixelFrame(void* handle);

    __declspec(dllexport) void __cdecl SpoutBridge_Stop(void* handle);

    __declspec(dllexport) void __cdecl SpoutBridge_Destroy(void* handle);

    __declspec(dllexport) int32_t __cdecl SpoutBridge_GetStatus(void* handle, SpoutBridgeStatus* status);

#ifdef __cplusplus
}
#endif
