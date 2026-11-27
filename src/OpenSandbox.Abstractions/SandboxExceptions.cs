namespace OpenSandbox.Abstractions;

public class SandboxException(string code, string message, int statusCode, Exception? innerException = null)
    : Exception(message, innerException)
{
    public string Code { get; } = code;
    public int StatusCode { get; } = statusCode;
}

public sealed class SandboxValidationException(string message, string code = "InvalidArgument", Exception? innerException = null)
    : SandboxException(code, message, 400, innerException);

public sealed class SandboxForbiddenException(string message, string code = "Forbidden", Exception? innerException = null)
    : SandboxException(code, message, 403, innerException);

public sealed class SandboxNotFoundException(string message, string code = "NotFound", Exception? innerException = null)
    : SandboxException(code, message, 404, innerException);

public sealed class SandboxConflictException(string message, string code = "Conflict", Exception? innerException = null)
    : SandboxException(code, message, 409, innerException);
