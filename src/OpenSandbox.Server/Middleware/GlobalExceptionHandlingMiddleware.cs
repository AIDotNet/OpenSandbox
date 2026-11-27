using OpenSandbox.Abstractions;

namespace OpenSandbox.Server.Middleware;

public sealed class GlobalExceptionHandlingMiddleware(
    RequestDelegate next,
    ILogger<GlobalExceptionHandlingMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // Client disconnected or aborted the request.
        }
        catch (Exception ex)
        {
            if (context.Response.HasStarted)
            {
                logger.LogWarning(ex, "Unhandled exception occurred after response started for {Method} {Path}.", context.Request.Method, context.Request.Path);
                throw;
            }

            var (statusCode, code, message) = MapException(ex);
            if (statusCode >= 500)
            {
                logger.LogError(ex, "Unhandled server error for {Method} {Path}.", context.Request.Method, context.Request.Path);
            }
            else
            {
                logger.LogWarning("Request failed with {StatusCode} ({Code}) for {Method} {Path}: {Message}", statusCode, code, context.Request.Method, context.Request.Path, message);
            }

            context.Response.Clear();
            context.Response.StatusCode = statusCode;
            await context.Response.WriteAsJsonAsync(new
            {
                error = new
                {
                    code,
                    message
                }
            });
        }
    }

    private static (int StatusCode, string Code, string Message) MapException(Exception ex)
    {
        return ex switch
        {
            SandboxException sandboxEx => (sandboxEx.StatusCode, sandboxEx.Code, sandboxEx.Message),
            DirectoryNotFoundException dirEx => (StatusCodes.Status404NotFound, "DirectoryNotFound", dirEx.Message),
            FileNotFoundException fileEx => (StatusCodes.Status404NotFound, "NotFound", fileEx.Message),
            UnauthorizedAccessException authEx => (StatusCodes.Status403Forbidden, "Forbidden", authEx.Message),
            TimeoutException timeoutEx => (StatusCodes.Status504GatewayTimeout, "Timeout", timeoutEx.Message),
            FormatException formatEx => (StatusCodes.Status400BadRequest, "InvalidArgument", formatEx.Message),
            ArgumentException argEx => (StatusCodes.Status400BadRequest, "InvalidArgument", argEx.Message),
            InvalidOperationException invalidOpEx => (StatusCodes.Status400BadRequest, "InvalidOperation", invalidOpEx.Message),
            _ => (StatusCodes.Status500InternalServerError, "InternalError", "An unexpected internal error occurred.")
        };
    }
}
