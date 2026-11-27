using OpenSandbox.Contracts;
using OpenSandbox.Server.Services;

namespace OpenSandbox.Server.Endpoints;

public static class SandboxFileEndpoints
{
    public static RouteGroupBuilder MapSandboxFileEndpoints(this RouteGroupBuilder v1)
    {
        v1.MapGet("/sandboxes/{id}/files", async (string id, HttpContext httpContext, OpenSandboxService sandboxService, CancellationToken cancellationToken) =>
        {
            var path = httpContext.Request.Query["path"].ToString();

            try
            {
                var result = await sandboxService.ListFilesAsync(id, path, cancellationToken);
                return result == null ? Results.NotFound() : Results.Ok(result);
            }
            catch (DirectoryNotFoundException ex)
            {
                return Results.NotFound(new { error = new { code = "DirectoryNotFound", message = ex.Message } });
            }
        });

        v1.MapGet("/sandboxes/{id}/files/content", async (string id, HttpContext httpContext, OpenSandboxService sandboxService, CancellationToken cancellationToken) =>
        {
            var path = httpContext.Request.Query["path"].ToString();
            if (string.IsNullOrWhiteSpace(path))
            {
                return Results.BadRequest(new { error = new { code = "InvalidArgument", message = "path is required." } });
            }

            var result = await sandboxService.ReadFileAsync(id, path, cancellationToken);
            return result == null ? Results.NotFound() : Results.Ok(result);
        });

        v1.MapPost("/sandboxes/{id}/files/content", async (string id, WriteFileRequest request, OpenSandboxService sandboxService, CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.Path))
            {
                return Results.BadRequest(new { error = new { code = "InvalidArgument", message = "path is required." } });
            }

            var ok = await sandboxService.WriteFileAsync(id, request, cancellationToken);
            return ok ? Results.Ok(new { success = true }) : Results.NotFound();
        });

        v1.MapGet("/sandboxes/{id}/files/raw", async (string id, HttpContext httpContext, OpenSandboxService sandboxService, CancellationToken cancellationToken) =>
        {
            var path = httpContext.Request.Query["path"].ToString();
            if (string.IsNullOrWhiteSpace(path))
            {
                return Results.BadRequest(new { error = new { code = "InvalidArgument", message = "path is required." } });
            }

            var result = await sandboxService.ReadFileRawAsync(id, path, cancellationToken);
            return result == null
                ? Results.NotFound()
                : Results.File(result.Content, "application/octet-stream", result.FileName);
        });

        v1.MapPut("/sandboxes/{id}/files/raw", async (string id, HttpContext httpContext, OpenSandboxService sandboxService, CancellationToken cancellationToken) =>
        {
            var path = httpContext.Request.Query["path"].ToString();
            if (string.IsNullOrWhiteSpace(path))
            {
                return Results.BadRequest(new { error = new { code = "InvalidArgument", message = "path is required." } });
            }

            using var ms = new MemoryStream();
            await httpContext.Request.Body.CopyToAsync(ms, cancellationToken);
            var ok = await sandboxService.WriteFileRawAsync(id, path, ms.ToArray(), cancellationToken);
            return ok ? Results.Ok(new { success = true }) : Results.NotFound();
        });

        v1.MapPost("/sandboxes/{id}/files/search", async (string id, SearchFilesRequest request, OpenSandboxService sandboxService, CancellationToken cancellationToken) =>
        {
            var result = await sandboxService.SearchFilesAsync(id, request, cancellationToken);
            return result == null ? Results.NotFound() : Results.Ok(result);
        });

        v1.MapPost("/sandboxes/{id}/directories", async (string id, CreateDirectoryRequest request, OpenSandboxService sandboxService, CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.Path))
            {
                return Results.BadRequest(new { error = new { code = "InvalidArgument", message = "path is required." } });
            }

            var ok = await sandboxService.CreateDirectoryAsync(id, request, cancellationToken);
            return ok ? Results.Ok(new { success = true }) : Results.NotFound();
        });

        v1.MapPost("/sandboxes/{id}/files/move", async (string id, MovePathRequest request, OpenSandboxService sandboxService, CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.SourcePath) || string.IsNullOrWhiteSpace(request.DestinationPath))
            {
                return Results.BadRequest(new { error = new { code = "InvalidArgument", message = "sourcePath and destinationPath are required." } });
            }

            var ok = await sandboxService.MovePathAsync(id, request, cancellationToken);
            return ok ? Results.Ok(new { success = true }) : Results.NotFound();
        });

        v1.MapPost("/sandboxes/{id}/files/copy", async (string id, CopyPathRequest request, OpenSandboxService sandboxService, CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.SourcePath) || string.IsNullOrWhiteSpace(request.DestinationPath))
            {
                return Results.BadRequest(new { error = new { code = "InvalidArgument", message = "sourcePath and destinationPath are required." } });
            }

            var ok = await sandboxService.CopyPathAsync(id, request, cancellationToken);
            return ok ? Results.Ok(new { success = true }) : Results.NotFound();
        });

        v1.MapDelete("/sandboxes/{id}/files", async (string id, HttpContext httpContext, OpenSandboxService sandboxService, CancellationToken cancellationToken) =>
        {
            var path = httpContext.Request.Query["path"].ToString();
            if (string.IsNullOrWhiteSpace(path))
            {
                return Results.BadRequest(new { error = new { code = "InvalidArgument", message = "path is required." } });
            }

            var recursive = bool.TryParse(httpContext.Request.Query["recursive"].ToString(), out var parsed) && parsed;
            var ok = await sandboxService.DeletePathAsync(id, path, recursive, cancellationToken);
            return ok ? Results.NoContent() : Results.NotFound();
        });

        return v1;
    }
}
