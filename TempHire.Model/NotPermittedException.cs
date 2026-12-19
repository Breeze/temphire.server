namespace TempHire.Model;

/// <summary>
/// Thrown for something the user may not do, such as a save by a user who is not an editor.  The
/// server answers it with 403 and sends its message to the user, so write it for them.
/// <para>
/// Not an <see cref="UnauthorizedAccessException"/>: .NET throws that itself when the server may not
/// open a file, with the file's path in the message.
/// </para>
/// </summary>
public class NotPermittedException(string message) : Exception(message)
{
}
