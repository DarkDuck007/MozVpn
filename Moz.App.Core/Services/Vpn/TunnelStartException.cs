using System;

namespace Moz.App.Core.Services.Vpn;

/// <summary>
/// The tunnel could not start for a reason we recognise. <see cref="WhatHappened"/> and <see cref="Hint"/> are
/// shown to the user as they are; the message (the technical detail) goes under "Details" and to the log.
/// </summary>
public sealed class TunnelStartException(string whatHappened, string hint, string detail, Exception? inner = null)
    : Exception(detail, inner)
{
    public string WhatHappened { get; } = whatHappened;
    public string Hint { get; } = hint;
}
