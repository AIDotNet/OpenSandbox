using System.Security.Claims;
using OpenSandbox.Contracts;
using OpenSandbox.OpenClaw.Contracts;
using OpenSandbox.OpenClaw.Data;
using OpenSandbox.OpenClaw.Services;

namespace OpenSandbox.OpenClaw.Endpoints;

public static class ContainerFileEndpoints
{
    public static RouteGroupBuilder MapContainerFileEndpoints(this RouteGroupBuilder api)
    {
        api.MapGet("/containers/{containerId}/files", async (string containerId, string? path, ClaimsPrincipal principal, OpenClawDbContext dbContext, OpenSandboxGateway gateway, CancellationToken cancellationToken) =>
        {
            var (_, instance, error) = await EndpointHelpers.ResolveAuthorizedContainerWithServerAsync(containerId, principal, dbContext, cancellationToken);
            if (error != null)
            {
                return error;
            }

            var workspaceRoot = WorkspacePathResolver.GetWorkspaceRootPath(instance!);
            if (!WorkspacePathResolver.TryResolveScopedContainerPath(path, workspaceRoot, out var scopedPath))
            {
                return Results.BadRequest(new { message = $"路径超出工作区范围：{workspaceRoot}" });
            }

            try
            {
                var result = await gateway.ListFilesAsync(instance!.SandboxServer!.BaseUrl, instance.SandboxServer.ApiToken, instance.SandboxId!, scopedPath, cancellationToken);
                return result == null ? Results.NotFound() : Results.Ok(result);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway, title: "上游沙盒文件列表失败");
            }
        }).RequireAuthorization();

        api.MapGet("/containers/{containerId}/files/content", async (string containerId, string path, ClaimsPrincipal principal, OpenClawDbContext dbContext, OpenSandboxGateway gateway, CancellationToken cancellationToken) =>
        {
            var (_, instance, error) = await EndpointHelpers.ResolveAuthorizedContainerWithServerAsync(containerId, principal, dbContext, cancellationToken);
            if (error != null)
            {
                return error;
            }

            var workspaceRoot = WorkspacePathResolver.GetWorkspaceRootPath(instance!);
            if (!WorkspacePathResolver.TryResolveScopedContainerPath(path, workspaceRoot, out var scopedPath))
            {
                return Results.BadRequest(new { message = $"路径超出工作区范围：{workspaceRoot}" });
            }

            try
            {
                var result = await gateway.ReadFileAsync(instance!.SandboxServer!.BaseUrl, instance.SandboxServer.ApiToken, instance.SandboxId!, scopedPath, cancellationToken);
                return result == null ? Results.NotFound() : Results.Ok(result);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway, title: "上游沙盒文件读取失败");
            }
        }).RequireAuthorization();

        api.MapPost("/containers/{containerId}/files/content", async (string containerId, DeploymentWriteFileRequest request, ClaimsPrincipal principal, OpenClawDbContext dbContext, OpenSandboxGateway gateway, CancellationToken cancellationToken) =>
        {
            var (_, instance, error) = await EndpointHelpers.ResolveAuthorizedContainerWithServerAsync(containerId, principal, dbContext, cancellationToken);
            if (error != null)
            {
                return error;
            }

            var workspaceRoot = WorkspacePathResolver.GetWorkspaceRootPath(instance!);
            if (!WorkspacePathResolver.TryResolveScopedContainerPath(request.Path, workspaceRoot, out var scopedPath))
            {
                return Results.BadRequest(new { message = $"路径超出工作区范围：{workspaceRoot}" });
            }

            try
            {
                var ok = await gateway.WriteFileAsync(instance!.SandboxServer!.BaseUrl, instance.SandboxServer.ApiToken, instance.SandboxId!, new WriteFileRequest { Path = scopedPath, ContentBase64 = request.ContentBase64 }, cancellationToken);
                return ok ? Results.Ok() : Results.NotFound();
            }
            catch (InvalidOperationException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway, title: "上游沙盒文件保存失败");
            }
        }).RequireAuthorization();

        api.MapPost("/containers/{containerId}/directories", async (string containerId, DeploymentCreateDirectoryRequest request, ClaimsPrincipal principal, OpenClawDbContext dbContext, OpenSandboxGateway gateway, CancellationToken cancellationToken) =>
        {
            var (_, instance, error) = await EndpointHelpers.ResolveAuthorizedContainerWithServerAsync(containerId, principal, dbContext, cancellationToken);
            if (error != null)
            {
                return error;
            }

            var workspaceRoot = WorkspacePathResolver.GetWorkspaceRootPath(instance!);
            if (!WorkspacePathResolver.TryResolveScopedContainerPath(request.Path, workspaceRoot, out var scopedPath))
            {
                return Results.BadRequest(new { message = $"路径超出工作区范围：{workspaceRoot}" });
            }

            try
            {
                var ok = await gateway.CreateDirectoryAsync(instance!.SandboxServer!.BaseUrl, instance.SandboxServer.ApiToken, instance.SandboxId!, new CreateDirectoryRequest { Path = scopedPath }, cancellationToken);
                return ok ? Results.Ok() : Results.NotFound();
            }
            catch (InvalidOperationException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway, title: "上游沙盒目录创建失败");
            }
        }).RequireAuthorization();

        api.MapPost("/containers/{containerId}/files/move", async (string containerId, DeploymentMovePathRequest request, ClaimsPrincipal principal, OpenClawDbContext dbContext, OpenSandboxGateway gateway, CancellationToken cancellationToken) =>
        {
            var (_, instance, error) = await EndpointHelpers.ResolveAuthorizedContainerWithServerAsync(containerId, principal, dbContext, cancellationToken);
            if (error != null)
            {
                return error;
            }

            var workspaceRoot = WorkspacePathResolver.GetWorkspaceRootPath(instance!);
            if (!WorkspacePathResolver.TryResolveScopedContainerPath(request.SourcePath, workspaceRoot, out var scopedSourcePath)
                || !WorkspacePathResolver.TryResolveScopedContainerPath(request.DestinationPath, workspaceRoot, out var scopedDestinationPath))
            {
                return Results.BadRequest(new { message = $"路径超出工作区范围：{workspaceRoot}" });
            }

            try
            {
                var ok = await gateway.MovePathAsync(instance!.SandboxServer!.BaseUrl, instance.SandboxServer.ApiToken, instance.SandboxId!, new MovePathRequest { SourcePath = scopedSourcePath, DestinationPath = scopedDestinationPath }, cancellationToken);
                return ok ? Results.Ok() : Results.NotFound();
            }
            catch (InvalidOperationException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway, title: "上游沙盒路径移动失败");
            }
        }).RequireAuthorization();

        api.MapPost("/containers/{containerId}/files/copy", async (string containerId, DeploymentCopyPathRequest request, ClaimsPrincipal principal, OpenClawDbContext dbContext, OpenSandboxGateway gateway, CancellationToken cancellationToken) =>
        {
            var (_, instance, error) = await EndpointHelpers.ResolveAuthorizedContainerWithServerAsync(containerId, principal, dbContext, cancellationToken);
            if (error != null)
            {
                return error;
            }

            var workspaceRoot = WorkspacePathResolver.GetWorkspaceRootPath(instance!);
            if (!WorkspacePathResolver.TryResolveScopedContainerPath(request.SourcePath, workspaceRoot, out var scopedSourcePath)
                || !WorkspacePathResolver.TryResolveScopedContainerPath(request.DestinationPath, workspaceRoot, out var scopedDestinationPath))
            {
                return Results.BadRequest(new { message = $"路径超出工作区范围：{workspaceRoot}" });
            }

            try
            {
                var ok = await gateway.CopyPathAsync(instance!.SandboxServer!.BaseUrl, instance.SandboxServer.ApiToken, instance.SandboxId!, new CopyPathRequest { SourcePath = scopedSourcePath, DestinationPath = scopedDestinationPath }, cancellationToken);
                return ok ? Results.Ok() : Results.NotFound();
            }
            catch (InvalidOperationException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway, title: "上游沙盒路径复制失败");
            }
        }).RequireAuthorization();

        api.MapDelete("/containers/{containerId}/files", async (string containerId, string path, bool recursive, ClaimsPrincipal principal, OpenClawDbContext dbContext, OpenSandboxGateway gateway, CancellationToken cancellationToken) =>
        {
            var (_, instance, error) = await EndpointHelpers.ResolveAuthorizedContainerWithServerAsync(containerId, principal, dbContext, cancellationToken);
            if (error != null)
            {
                return error;
            }

            var workspaceRoot = WorkspacePathResolver.GetWorkspaceRootPath(instance!);
            if (!WorkspacePathResolver.TryResolveScopedContainerPath(path, workspaceRoot, out var scopedPath))
            {
                return Results.BadRequest(new { message = $"路径超出工作区范围：{workspaceRoot}" });
            }

            try
            {
                var ok = await gateway.DeletePathAsync(instance!.SandboxServer!.BaseUrl, instance.SandboxServer.ApiToken, instance.SandboxId!, scopedPath, recursive, cancellationToken);
                return ok ? Results.NoContent() : Results.NotFound();
            }
            catch (InvalidOperationException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway, title: "上游沙盒路径删除失败");
            }
        }).RequireAuthorization();

        return api;
    }
}
