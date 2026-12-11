using Trell.Engine;

namespace Trell.Apps;

/// <summary>
/// The image files in a worker's public resources directory that an app may show: those whose
/// extension and size the policy allows, and whose path <c>context.publicUrl</c> accepts.
/// </summary>
sealed class PublicFiles(string codeDirectory, AppHtmlPolicy policy) {
    readonly string codeDirectory = Path.GetFullPath(codeDirectory);

    static readonly Dictionary<string, string> ContentTypes = new() {
        ["png"] = "image/png",
        ["jpg"] = "image/jpeg",
        ["jpeg"] = "image/jpeg",
        ["gif"] = "image/gif",
        ["webp"] = "image/webp",
        ["avif"] = "image/avif",
        ["ico"] = "image/x-icon",
        ["svg"] = "image/svg+xml",
    };

    string Directory => Path.Join(codeDirectory, PublicResources.DirectoryPath);

    /// <summary>The Content-Type for an image path, or null when apps may not show that type.</summary>
    public string? ContentType(string path) {
        var dot = path.LastIndexOf('.');
        if (dot < 0) {
            return null;
        }
        var ext = path[(dot + 1)..].ToLowerInvariant();
        return policy.PublicResourceExtensions.Contains(ext) && ContentTypes.TryGetValue(ext, out var type)
            ? type
            : null;
    }

    /// <summary>
    /// The full path of the image at <paramref name="path"/>, relative to the public resources
    /// directory, or null with the reason when an app may not show it.
    /// </summary>
    public string? Find(string path, out string? reason) {
        if (ContentType(path) is null) {
            reason = $"\"{path}\" is not one of the image types apps may show: "
                + string.Join(", ", policy.PublicResourceExtensions);
            return null;
        }
        // PublicResources applies the same path, case, and link rules as context.publicUrl.
        var resolved = new PublicResources("http://localhost/", codeDirectory).Resolve(path);
        if (resolved.Error is not null) {
            reason = resolved.Error;
            return null;
        }
        var file = Path.Join([codeDirectory, .. PublicResources.DirectoryPath.Split('/'), .. path.Split('/')]);
        if (new FileInfo(file).Length > policy.PublicResourceMaxBytes) {
            reason = $"\"{path}\" is larger than {policy.PublicResourceMaxBytes} bytes";
            return null;
        }
        reason = null;
        return file;
    }

    /// <summary>The paths, relative to the public resources directory, of every image an app may show.</summary>
    public List<string> ImagePaths() {
        if (!System.IO.Directory.Exists(Directory)) {
            return [];
        }
        var paths = new List<string>();
        var options = new EnumerationOptions {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        foreach (var file in System.IO.Directory.EnumerateFiles(Directory, "*", options)) {
            var relative = Path.GetRelativePath(Directory, file).Replace('\\', '/');
            if (Find(relative, out _) is not null) {
                paths.Add(relative);
            }
        }
        paths.Sort(StringComparer.Ordinal);
        return paths;
    }

    /// <summary>
    /// The URLs, under <paramref name="prefix"/>, of every image an app may show. The prefix
    /// must be an absolute http or https URL: the sanitizer keeps any src in this set, so a
    /// relative prefix would let relative URLs through.
    /// </summary>
    public HashSet<string> ImageUrls(string prefix) {
        if (!Uri.TryCreate(prefix, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || !prefix.StartsWith(uri.Scheme + "://", StringComparison.OrdinalIgnoreCase)) {
            throw new ArgumentException($"The public resources prefix must be an absolute http or https URL: {prefix}", nameof(prefix));
        }
        var resources = new PublicResources(prefix, codeDirectory);
        return ImagePaths().Select(resources.Url).ToHashSet(StringComparer.Ordinal);
    }
}
