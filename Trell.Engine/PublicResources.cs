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
    readonly string codeDirectory;

    public PublicResources(string? urlPrefix, string codeDirectory) {
        this.urlPrefix = string.IsNullOrEmpty(urlPrefix) ? null : urlPrefix;
        this.codeDirectory = Path.GetFullPath(codeDirectory);
    }

    /// <summary>
    /// Returns the URL of the file at <paramref name="path"/>, relative to the public resources
    /// directory. The path follows the rules for code file names: letters, digits, '_', '-',
    /// '.', and '/' only, no "..", no segment that starts or ends with '.', and the case must
    /// match the file on disk. The file and the directories that lead to it from the code
    /// directory must not be symbolic links, junctions, or other reparse points. Throws <see cref="ArgumentException"/> when the path breaks a
    /// rule, <see cref="FileNotFoundException"/> when no such file exists, and
    /// <see cref="InvalidOperationException"/> when the work order gave no URL prefix.
    /// </summary>
    public string Url(string path) {
        if (!TryParsePath(path, out var trellPath)) {
            throw new ArgumentException(
                $"\"{path}\" is not a valid public resource path. Use a path relative to "
                    + $"{DirectoryPath} made of letters, digits, '_', '-', '.', and '/', "
                    + "with no \"..\", \".\", or empty segments."
            );
        }

        string[] segments = [.. DirectoryPath.Split('/'), .. trellPath.PathSegments];
        var file = Path.Join([codeDirectory, .. segments]);
        if (!File.Exists(file)) {
            throw new FileNotFoundException(
                $"\"{path}\" not found in {DirectoryPath}",
                path
            );
        }
        // Names must match exactly, as for code files, so that the URL also works when the host
        // serves the files from a case-sensitive store. The check starts at the code directory so
        // that it covers the names of the public resources directory too.
        if (CodeFileCase.TryFindCaseMismatch(codeDirectory, file, out var pathOnDisk)) {
            throw new FileNotFoundException(
                $"\"{path}\" not found in {DirectoryPath}; the file on disk is \"{pathOnDisk}\"",
                path
            );
        }
        // A host that serves the files from a git tree or another store sees a link as a link,
        // not as its target, so a link would give a URL that fails. Refusing links also keeps
        // the URL from naming a file outside the public resources directory.
        for (int i = 1; i <= segments.Length; i++) {
            var current = Path.Join([codeDirectory, .. segments[..i]]);
            if (new FileInfo(current).Attributes.HasFlag(FileAttributes.ReparsePoint)) {
                var link = string.Join('/', segments[..i]);
                throw new FileNotFoundException(
                    $"\"{path}\" not found in {DirectoryPath}; \"{link}\" is a link, "
                        + "and public resources must be plain files and directories",
                    path
                );
            }
        }

        if (urlPrefix is null) {
            throw new InvalidOperationException(
                "This work order has no public resources URL, so the host does not serve "
                    + $"{DirectoryPath}."
            );
        }

        return UrlUnder(urlPrefix, trellPath.PathSegments);
    }

    /// <summary>Whether <paramref name="path"/> follows the path rules of <see cref="Url"/>.</summary>
    public static bool IsValidPath(string path) => TryParsePath(path, out _);

    static bool TryParsePath(string path, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TrellPath? trellPath) =>
        TrellPath.TryParseRelativeKeepingCase(path, out trellPath)
        && !path.EndsWith('/')
        && !trellPath.PathSegments.Contains(".");

    /// <summary>
    /// The URL under <paramref name="urlPrefix"/> of the file at <paramref name="path"/>, a
    /// path for which <see cref="IsValidPath"/> is true. Unlike <see cref="Url"/>, it does not
    /// look at the disk.
    /// </summary>
    public static string UrlUnder(string urlPrefix, string path) => UrlUnder(urlPrefix, path.Split('/'));

    static string UrlUnder(string urlPrefix, IEnumerable<string> segments) {
        var encoded = string.Join('/', segments.Select(Uri.EscapeDataString));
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
