namespace Moz.App.Core.Models;

/// <summary>What an activity ring (Moz_Avalonia.Controls.ActivityRing) is telling the user. Each value has its own colors in the frontend's ring palette.</summary>
public enum RingActivity
{
    /// <summary>Nothing in progress: the ring fades out.</summary>
    None,

    /// <summary>A connection is being established: a green comet with no visible track.</summary>
    Connecting,

    /// <summary>The Moz connection is up while something slow runs on top of it (tunnel restart, TUN switch…): yellow on green.</summary>
    Working,

    /// <summary>The Moz connection dropped and is being re-established: yellow on red.</summary>
    Reconnecting,
}
