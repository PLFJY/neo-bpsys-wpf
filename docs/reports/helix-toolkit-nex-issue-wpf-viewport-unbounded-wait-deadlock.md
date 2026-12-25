# WPF HelixViewport blocks the UI thread forever on GPU fences with no timeout or device-lost recovery

## Summary

`HelixViewport.OnRender` and `OnCompositionRendering` call `Engine.WaitForIdle()` synchronously on the WPF UI thread. `Engine.WaitForIdle()` calls `IContext.Wait(handle)` for every pending submit, which on Vulkan enters `VulkanImmediateCommands.Wait` and calls `vkWaitForFences(device, 1, &fence, VK_TRUE, UINT64_MAX)` while holding `SubmitLock`. There is no timeout, no device-lost check, no cancellation, and no way for the UI to stay responsive if a fence never signals.

Any GPU fault (for example the stale static-index draw in the companion issue) therefore turns a renderer error into an unrecoverable application deadlock: the WPF message loop is blocked in the render callback, the window stops responding, and only terminating the process or resetting the GPU recovers. This happened twice during character-preview switches in the host application, including once after the host pinned `GraphicsSettings.MaxFrameInFlight = 1`.

## Environment

- HelixToolkit.Nex 1.4.0 (`3876748883007972abdde61651f32e20cafd8ee7`)
- `HelixToolkit.Nex.Wpf` / `HelixToolkit.Nex.WPF.HelixViewport` on .NET 10 WPF
- Windows / WDDM, NVIDIA GeForce RTX 4080, driver 621.40
- `vulkan-1` immediate-commands backend (`VulkanImmediateCommands`)

## Observed behavior

- After a model/preview switch, Windows logs `nvlddmkm` Event ID 153 and Event ID 13 (`MMU Fault`, `Graphics SM Warp Exception`); the GPU engine for the process stays near 100% and no fence completion arrives.
- The main/UI thread stack captured from the live process shows:

```
HelixToolkit.Nex.Wpf.HelixViewport.OnRender(DrawingContext)
  -> HelixToolkit.Nex.Engine.Engine.WaitForIdle()
     -> HelixToolkit.Nex.Engine.Engine.Wait...
        -> HelixToolkit.Nex.Graphics.Vulkan.VulkanImmediateCommands.Wait(...)
```

- All worker threads are idle, the process is `Responding = False`, and CPU time is consumed by the blocked GPU work; the UI never recovers. A second process exhibited the same stack after `GraphicsSettings.MaxFrameInFlight = 1` was set by the host.

## Problem code

`Source/HelixToolkit-Nex/HelixToolkit.Nex.WPF/HelixViewport.cs` lines 65–85:

```csharp
protected override void OnRender(DrawingContext drawingContext)
{
    if (_lifecycle.State == ViewportLifecycleState.Loaded && ... )
    {
        Engine.WaitForIdle();          // UI thread blocks here
        _d3dImage.Lock();
        _d3dImage.AddDirtyRect(...);
        _d3dImage.Unlock();
        drawingContext.DrawImage(...);
    }
    base.OnRender(drawingContext);
}
```

The composition callback does the same after rendering (`HelixViewport.cs` lines 234–265):

```csharp
if (!Render((float)ActualWidth, (float)ActualHeight, session.ImportedTexture.Handle))
    return;
if (session.RequiresCopy)
{
    // The Vulkan submission must finish before the D3D11 copy reads the NT texture.
    Engine?.WaitForIdle();
    KeyedMutexCopyResult copyResult = session.CopyToBackBuffer();
    ...
}
```

`Source/HelixToolkit-Nex/HelixToolkit.Nex.Engine/Engine.cs` lines 579–590:

```csharp
public void WaitForIdle()
{
    for (var i = 0; i < _submitHandles.Length; ++i)
    {
        var handle = _submitHandles[i];
        if (!handle.Empty)
        {
            Context.Wait(handle);
        }
        _submitHandles[i] = default;
    }
}
```

`Source/HelixToolkit-Nex/HelixToolkit.Nex.Graphics.Vulkan/VulkanImmediateCommands.cs` lines 740–790:

```csharp
public void Wait(in SubmitHandle handle, bool reset = true)
{
    ...
    lock (SubmitLock)
    {
        var buf = _buffers[handle.BufferIndex];
        if (buf.IsAvailable) return;
        if (buf.Handle.SubmitId != handle.SubmitId) return;
        if (buf.IsEncoding) { ... return; }
        unsafe
        {
            var fence = buf.Fence;
            VK.vkWaitForFences(_device, 1, &fence, VkBool32.True, ulong.MaxValue).CheckResult();
        }
        if (reset) { buf.Reset(); _freeStack.Push(handle.BufferIndex); }
    }
}
```

The same infinite `UINT64_MAX` wait is used in `WaitAll` (line 813), in buffer retire/acquire paths (lines 294, 779), in `VulkanTransferQueue` (lines 286, 470, 556), and in the swapchain (`VulkanSwapchain.cs` line 559).

## Trigger conditions

1. The viewport is loaded and `OnRender` or `OnCompositionRendering` runs on the WPF UI thread.
2. A GPU submission's completion fence does not signal (GPU MMU fault, device lost, driver hang, or a lost/reset device). This can be triggered by any upstream GPU bug such as the stale static-index draw or the DrawStreamBase ring-buffer overwrite.
3. `Engine.WaitForIdle()` / `Engine.WaitForLastSubmit()` / `IContext.WaitAll()` is called; the UI thread enters the infinite fence wait. Because the UI thread cannot pump WPF messages, the window is permanently unresponsive.
4. Additional threads that attempt to submit work contend on `SubmitLock` and also block while the UI thread holds it.

## Impact

- Any recoverable GPU fault becomes a permanent application hang instead of a recoverable render error.
- Users cannot close the window or switch scenes; terminating the process while the GPU is wedged can escalate to a system-wide graphics freeze or reset loop (observed on this machine).
- `OnRender` must never perform an unbounded blocking wait; WPF composition callbacks should not block the dispatcher on external GPU fences.

## Suggested fix

1. Make the Vulkan wait bounded and check the Vulkan result: poll `vkWaitForFences` with a finite timeout (or use a fence-wait with periodic checks), detect `VK_ERROR_DEVICE_LOST`/`VK_TIMEOUT`, and surface a typed error to the host. Never pass `UINT64_MAX` from a method reachable on the UI thread.
2. Expose asynchronous/non-blocking frame completion to `HelixViewport`: use `vkGetFenceStatus`/`IsReady` or a render-thread-driven presentation; do not call `Engine.WaitForIdle()` inside `OnRender`. For the D3D11 keyed-mutex copy, synchronize with a fence/semaphore or skip the frame when the fence is not ready instead of blocking the dispatcher.
3. On device loss or wait timeout, recreate the context/session and report an error instead of leaving the engine in a permanently wedged state; make `WaitForIdle` not clear submit handles if the wait failed.
4. Add a host-visible diagnostic or timeout/cancellation path so applications can recover instead of requiring a process kill.

I can share the full process stacks and logs if useful.
