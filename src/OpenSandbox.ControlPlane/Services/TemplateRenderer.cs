using System.Text.RegularExpressions;
using OpenSandbox.Abstractions;
using OpenSandbox.ControlPlane.Contracts;

namespace OpenSandbox.ControlPlane.Services;

public sealed record RenderedFile(string Path, string Content);

public sealed record RenderedTemplateResult(
    Dictionary<string, string> Env,
    List<RenderedFile> Files,
    Dictionary<string, string> SecretParameters);

public static partial class TemplateRenderer
{
    [GeneratedRegex(@"\{\{\s*([A-Za-z0-9_.-]+)\s*\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex PlaceholderRegex();

    public static RenderedTemplateResult Render(
        IReadOnlyCollection<TemplateParameterSpec> parameterSpecs,
        IReadOnlyDictionary<string, string>? envTemplates,
        IReadOnlyCollection<TemplateFileSpec>? fileTemplates,
        IReadOnlyDictionary<string, string>? suppliedParameters,
        IReadOnlyDictionary<string, string>? extraEnv,
        IReadOnlyDictionary<string, string> builtInContext)
    {
        var resolvedParams = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var secretParams = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (key, value) in builtInContext)
        {
            resolvedParams[key] = value;
        }

        var input = suppliedParameters == null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(suppliedParameters, StringComparer.OrdinalIgnoreCase);

        foreach (var spec in parameterSpecs)
        {
            if (string.IsNullOrWhiteSpace(spec.Name))
            {
                continue;
            }

            string? value;
            if (input.TryGetValue(spec.Name, out var supplied) && !string.IsNullOrEmpty(supplied))
            {
                value = supplied;
            }
            else if (spec.DefaultValue != null)
            {
                value = spec.DefaultValue;
            }
            else if (spec.Required)
            {
                throw new SandboxValidationException($"Required template parameter '{spec.Name}' was not provided.");
            }
            else
            {
                value = string.Empty;
            }

            if (spec.AllowedValues is { Count: > 0 }
                && !spec.AllowedValues.Contains(value, StringComparer.OrdinalIgnoreCase))
            {
                throw new SandboxValidationException(
                    $"Parameter '{spec.Name}' value '{value}' is not in allowed values: {string.Join(", ", spec.AllowedValues)}.");
            }

            resolvedParams[spec.Name] = value;
            if (spec.IsSecret && !string.IsNullOrEmpty(value))
            {
                secretParams[spec.Name] = value;
            }
        }

        // Also allow undeclared ad-hoc parameters to be substituted if supplied.
        foreach (var (key, value) in input)
        {
            resolvedParams.TryAdd(key, value);
        }

        var renderedEnv = new Dictionary<string, string>(StringComparer.Ordinal);
        if (envTemplates != null)
        {
            foreach (var (key, templateValue) in envTemplates)
            {
                renderedEnv[key] = RenderString(templateValue, resolvedParams);
            }
        }

        if (extraEnv != null)
        {
            foreach (var (key, value) in extraEnv)
            {
                renderedEnv[key] = value;
            }
        }

        var renderedFiles = new List<RenderedFile>();
        if (fileTemplates != null)
        {
            foreach (var file in fileTemplates)
            {
                if (string.IsNullOrWhiteSpace(file.Path))
                {
                    continue;
                }

                var renderedPath = RenderString(file.Path, resolvedParams);
                var renderedContent = RenderString(file.ContentTemplate, resolvedParams);
                renderedFiles.Add(new RenderedFile(renderedPath, renderedContent));
            }
        }

        return new RenderedTemplateResult(renderedEnv, renderedFiles, secretParams);
    }

    public static string RenderString(string template, IReadOnlyDictionary<string, string> variables)
    {
        if (string.IsNullOrEmpty(template))
        {
            return string.Empty;
        }

        return PlaceholderRegex().Replace(template, match =>
        {
            var key = match.Groups[1].Value;
            return variables.TryGetValue(key, out var val) ? val : match.Value;
        });
    }
}
