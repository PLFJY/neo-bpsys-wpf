#nullable enable

using System;

namespace neo_bpsys_wpf.Controls.Modern.Frame;

/// <summary>Provides details when a frame cannot create the requested navigation content.</summary>
public sealed class ModernFrameNavigationFailedEventArgs : EventArgs
{
    /// <summary>Initializes navigation failure event data.</summary>
    /// <param name="exception">The exception thrown while creating the destination content.</param>
    public ModernFrameNavigationFailedEventArgs(Exception exception) => Exception = exception;

    /// <summary>Gets the exception thrown while creating the destination content.</summary>
    public Exception Exception { get; }

    /// <summary>Gets or sets whether an event handler handled the failure.</summary>
    public bool Handled { get; set; }
}
