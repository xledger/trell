using Serilog;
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

    /// <summary>The most images <see cref="ImagePaths"/> lists.</summary>
    internal int MaxImages { get; init; } = 10_000;

    /// <summary>The most characters the paths that <see cref="ImagePaths"/> lists may hold in all.</summary>
    internal int MaxPathCharacters { get; init; } = 256 * 1024;

    /// <summary>
    /// The paths, relative to the public resources directory, of every image an app may show,
    /// sorted; or null when there are more than <see cref="MaxImages"/> of them, or their
    /// paths hold more than <see cref="MaxPathCharacters"/> characters in all.
    /// </summary>
    /// <remarks>
    /// A host can stop listing a large directory at limits like these and drop from its pages
    /// the images it did not list. A preview that showed them all would show images that the
    /// host drops, so past the limits the preview shows none. The limits also bound the work
    /// done on every request. The walk reads each directory once and takes names as they are on
    /// disk, so it needs no case check; it skips links, as <c>context.publicUrl</c> refuses them.
    /// </remarks>
    public List<string>? ImagePaths() {
        var root = new DirectoryInfo(codeDirectory);
        foreach (var segment in PublicResources.DirectoryPath.Split('/')) {
            // The name on disk must match exactly, and must not be a link.
            var match = root.EnumerateFileSystemInfos(segment, Options).FirstOrDefault();
            if (match is not DirectoryInfo dir || match.Name != segment || IsLink(match)) {
                return [];
            }
            root = dir;
        }
        var paths = new List<string>();
        var characters = 0;
        var pending = new Stack<(DirectoryInfo Directory, string Prefix)>();
        pending.Push((root, ""));
        while (pending.TryPop(out var next)) {
            foreach (var entry in next.Directory.EnumerateFileSystemInfos("*", Options)) {
                if (IsLink(entry)) {
                    continue;
                }
                var relative = next.Prefix + entry.Name;
                if (entry is DirectoryInfo sub) {
                    pending.Push((sub, relative + "/"));
                    continue;
                }
                if (!PublicResources.IsValidPath(relative)
                    || ContentType(relative) is null
                    || ((FileInfo)entry).Length > policy.PublicResourceMaxBytes) {
                    continue;
                }
                paths.Add(relative);
                characters += relative.Length;
                if (paths.Count > MaxImages || characters > MaxPathCharacters) {
                    return null;
                }
            }
        }
        paths.Sort(StringComparer.Ordinal);
        return paths;
    }

    static readonly EnumerationOptions Options = new() {
        IgnoreInaccessible = true,
        // Hidden and system files count, as they do for context.publicUrl.
        AttributesToSkip = 0,
        MatchType = MatchType.Simple,
    };

    static bool IsLink(FileSystemInfo entry) => entry.Attributes.HasFlag(FileAttributes.ReparsePoint);

    /// <summary>
    /// The URLs, under <paramref name="prefix"/>, of every image an app may show. The prefix
    /// must be an absolute http or https URL: the sanitizer keeps any src in this set, so a
    /// relative prefix would let relative URLs through. The set is empty when
    /// <see cref="ImagePaths"/> finds too many images.
    /// </summary>
    public HashSet<string> ImageUrls(string prefix) {
        if (!Uri.TryCreate(prefix, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || !prefix.StartsWith(uri.Scheme + "://", StringComparison.OrdinalIgnoreCase)) {
            throw new ArgumentException($"The public resources prefix must be an absolute http or https URL: {prefix}", nameof(prefix));
        }
        var paths = ImagePaths();
        if (paths is null) {
            Log.Warning(
                "{Directory} holds more than {MaxImages} images, or their paths hold more than {MaxPathCharacters} characters in all; app pages show none of them",
                PublicResources.DirectoryPath, MaxImages, MaxPathCharacters);
            return [];
        }
        return paths.Select(p => PublicResources.UrlUnder(prefix, p)).ToHashSet(StringComparer.Ordinal);
    }
}
