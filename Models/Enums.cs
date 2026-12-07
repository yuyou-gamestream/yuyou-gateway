namespace YuYou.Gateway.Models;

/// <summary>
/// What a viewer may do on a node. Two levels only: watch, or take the keyboard
/// and mouse. The numbers are kept (0 and 3) because they are already in the
/// database — 1 and 2 were the old "gamepad" and "desktop" levels, which were
/// never implemented separately and behave as Full.
/// </summary>
public enum ViewerRole
{
    Viewer = 0,   // watch only
    Full = 3,     // keyboard + mouse + gamepad
}

public enum SessionState
{
    Created = 0,
    Signaling = 1,
    Connected = 2,
    Streaming = 3,
    Stopped = 4,
    Failed = 5,
}

public enum NodeState
{
    Pending = 0,
    Online = 1,
    Draining = 2,
    Offline = 3,
}
