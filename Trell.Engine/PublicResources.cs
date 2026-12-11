using Trell.Engine.Utility.IO;

namespace Trell.Engine;

/// <summary>
/// Turns the path of a file in a worker's public resources directory into the URL at which the
/// host serves it. Workers reach this through <c>context.publicUrl(path)</c>.
/// </summary>
/// <remarks>
/// The public resources directory is <see cref="DirectoryPath"/> in the worker's code
/// directory. The host decides how and where it serves those files and tells Trell the URL
/// prefix through the work order. Trell only builds the URL and checks that the file exists, so
/// a worker learns about a misspelled or missing file when it builds the URL rather than when a
/// browser fails to load it.
/// </remarks>
public sealed class PublicResources {
    /// <summary>The public resources directory, relative to the worker's code directory.</summary>
    public const string DirectoryPath = ".trell/resources/public";

    readonly string? urlPrefix;
    readonly string directory;

    public PublicResources(string? urlPrefix, string codeDirectory) {
        this.urlPrefix = string.IsNullOrEmpty(urlPrefix) ? null : urlPrefix;
        directory = Path.GetFullPath(Path.Join(codeDirectory, DirectoryPath));
    }

    /// <summary>
    /// Returns the URL of the file at <paramref name="path"/>, relative to the public resources
    /// directory. The path follows the rules for code file names: letters, digits, '_', '-',
    /// '.', and '/' only, no "..", no segment that starts or ends with '.', and the case must
    /// match the file on disk. Throws <see cref="ArgumentException"/> when the path breaks a
    /// rule, <see cref="FileNotFoundException"/> when no such file exists, and
    /// <see cref="InvalidOperationException"/> when the work order gave no URL prefix.
    /// </summary>
    public string Url(string path) {
        if (!TrellPath.TryParseRelativeKeepingCase(path, out var trellPath)
            || path.EndsWith('/')
            || trellPath.PathSegments.Contains(".")
        ) {
            throw new ArgumentException(
                $"\"{path}\" is not a valid public resource path. Use a path relative to "
                    + $"{DirectoryPath} made of letters, digits, '_', '-', '.', and '/', "
                    + "with no \"..\", \".\", or empty segments."
            );
        }

        var file = Path.Join([directory, .. trellPath.PathSegments]);
        if (!File.Exists(file)) {
            throw new FileNotFoundException(
                $"\"{path}\" not found in {DirectoryPath}",
                path
            );
        }
        // Names must match exactly, as for code files, so that the URL also works when the host
        // serves the files from a case-sensitive store.
        if (CodeFileCase.TryFindCaseMismatch(directory, file, out var pathOnDisk)) {
            throw new FileNotFoundException(
                $"\"{path}\" not found in {DirectoryPath}; the file on disk is \"{pathOnDisk}\"",
                path
            );
        }

        if (urlPrefix is null) {
            throw new InvalidOperationException(
                "This work order has no public resources URL, so the host does not serve "
                    + $"{DirectoryPath}."
            );
        }

        var encoded = string.Join('/', trellPath.PathSegments.Select(Uri.EscapeDataString));
        return urlPrefix.EndsWith('/') ? urlPrefix + encoded : urlPrefix + "/" + encoded;
    }

    /// <summary>The URL of a public resource, or the reason there is none.</summary>
    public sealed record Resolution(string? Url, string? Error);

    /// <summary>
    /// Does what <see cref="Url"/> does, but returns the error message instead of throwing it.
    /// A script sees an exception from a host method only as a generic invocation error, so the
    /// script side of <c>context.publicUrl</c> calls this and throws the message itself.
    /// </summary>
    public Resolution Resolve(string path) {
        try {
            return new(Url(path), null);
        } catch (Exception e) when (
            e is ArgumentException or FileNotFoundException or InvalidOperationException
        ) {
            return new(null, e.Message);
        }
    }
}
