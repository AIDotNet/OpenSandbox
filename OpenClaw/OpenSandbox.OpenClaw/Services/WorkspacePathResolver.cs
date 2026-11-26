using System.Text.Json;
using OpenSandbox.OpenClaw.Domain;

namespace OpenSandbox.OpenClaw.Services;

public static class WorkspacePathResolver
{
    public static string GetWorkspaceRootPath(DeploymentInstance instance)
    {
        if (!string.IsNullOrWhiteSpace(instance.TemplateSnapshotJson))
        {
            try
            {
                using var document = JsonDocument.Parse(instance.TemplateSnapshotJson);
                if (document.RootElement.ValueKind == JsonValueKind.Object
                    && document.RootElement.TryGetProperty("workspaceMountPath", out var workspacePath)
                    && workspacePath.ValueKind == JsonValueKind.String)
                {
                    return NormalizeUnixPath(workspacePath.GetString());
                }
            }
            catch (JsonException)
            {
            }
        }

        return "/";
    }

    public static bool TryResolveScopedContainerPath(string? requestedPath, string workspaceRoot, out string scopedPath)
    {
        workspaceRoot = NormalizeUnixPath(workspaceRoot);

        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            scopedPath = workspaceRoot;
            return true;
        }

        var trimmedPath = requestedPath.Trim();
        if (!trimmedPath.StartsWith('/'))
        {
            trimmedPath = CombineUnixPath(workspaceRoot, trimmedPath);
        }

        scopedPath = NormalizeUnixPath(trimmedPath);
        if (workspaceRoot == "/")
        {
            return true;
        }

        return string.Equals(scopedPath, workspaceRoot, StringComparison.Ordinal)
            || scopedPath.StartsWith(workspaceRoot + "/", StringComparison.Ordinal);
    }

    public static string CombineUnixPath(string basePath, string relativePath)
    {
        var normalizedBase = NormalizeUnixPath(basePath);
        var normalizedRelative = (relativePath ?? string.Empty).Replace('\\', '/').Trim('/');
        if (string.IsNullOrWhiteSpace(normalizedRelative))
        {
            return normalizedBase;
        }

        return normalizedBase == "/"
            ? $"/{normalizedRelative}"
            : $"{normalizedBase}/{normalizedRelative}";
    }

    public static string NormalizeUnixPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "/";
        }

        var segments = path.Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var stack = new Stack<string>();

        foreach (var segment in segments)
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (stack.Count > 0)
                {
                    stack.Pop();
                }

                continue;
            }

            stack.Push(segment);
        }

        return stack.Count == 0 ? "/" : "/" + string.Join('/', stack.Reverse());
    }
}
