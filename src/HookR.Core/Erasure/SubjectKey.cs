namespace HookR.Core.Erasure;

/// <summary>
/// One subject key of an event, as the erasure index stores it: an HMAC of the value, never the value itself, and the
/// version of the HMAC key that made it (plan, Admin API, erasure).
/// </summary>
/// <param name="Hmac">HMAC-SHA256 of the value's UTF-8 bytes, 32 bytes.</param>
/// <param name="KeyVersion">The version of the HMAC key used.</param>
public sealed record SubjectKey(ReadOnlyMemory<byte> Hmac, int KeyVersion);
