namespace TempHire.Server.Persistence;

/// <summary>
/// A save bundle Breeze could not read into entities: the client sent something that isn't a valid
/// value for a property, such as <c>"soon"</c> for a date.  Answers 400 (see the exception filter in
/// Program.cs).  The deserializer's exception, which says what it couldn't read, is the inner one.
/// </summary>
public sealed class UnreadableSaveBundleException(Exception innerException)
    : Exception("The save could not be read: " + innerException.Message, innerException);
