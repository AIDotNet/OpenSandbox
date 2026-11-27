using OpenSandbox.Abstractions;

namespace OpenSandbox.ControlPlane.Middleware;

public sealed class ControlPlaneExceptionMiddleware(
    RequestDelegate next,
    ILogger<ControlPlaneExceptionMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (context.Response.HasStarted)
            {
                throw;
            }

            var (statusCode, code, message) = ex switch
            {
                SandboxException sb => (sb.StatusCode, sb.Code, sb.Message),
                ArgumentException arg => (StatusCodes.Status400BadRequest, "InvalidArgument", arg.Message),
                FormatException fmt => (StatusCodes.Status400BadRequest, "InvalidArgument", fmt.Message),
                InvalidOperationException inv => (StatusCodes.Status400BadRequest, "InvalidOperation", inv.Message),
                _ => (StatusCodes.Status500InternalServerError, "InternalError", "An unexpected internal error occurred.")
            };

            if (statusCode >= 500)
            {
                logger.LogError(ex, "Unhandled control-plane error on {Method} {Path}.", context.Request.Method, context.Request.Path);
            }

            context.Response.Clear();
            context.Response.StatusCode = statusCode;
            await context.Response.WriteAsJsonAsync(new { error = new { code, message } });
        }
    }
}
