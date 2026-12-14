using System.Net;

namespace Trell.Apps;

/// <summary>
/// The page and headers around an app's sanitized HTML. The app never sets headers itself.
/// </summary>
static class AppPage {
    /// <summary>
    /// The Content-Security-Policy for an app page. The page runs in a sandbox with forms only,
    /// so it has an opaque origin and runs no script. It may load images only from
    /// <paramref name="imageSource"/>, and post forms only to <paramref name="formAction"/>.
    /// Both are CSP source expressions, such as an absolute URL or <c>'none'</c>.
    /// </summary>
    public static string ContentSecurityPolicy(string imageSource, string formAction) =>
        "sandbox allow-forms; "
            + "default-src 'none'; "
            + "script-src 'none'; "
            // Safe only because the sanitizer removes every style attribute and <style>
            // element: the one inline style is the page's own platform stylesheet.
            + "style-src 'unsafe-inline'; "
            + $"img-src {imageSource}; "
            + "font-src 'none'; "
            + "media-src 'none'; "
            + "connect-src 'none'; "
            + $"form-action {formAction}; "
            + "frame-src 'none'; "
            + "child-src 'none'; "
            + "object-src 'none'; "
            + "base-uri 'none'; "
            + "frame-ancestors 'self'";

    static readonly string[] DeniedFeatures = [
        "camera", "microphone", "geolocation", "payment", "usb", "midi",
        "accelerometer", "gyroscope", "magnetometer", "display-capture",
    ];

    /// <summary>Every header an app page gets, with the CSP built from the two sources.</summary>
    public static Dictionary<string, string> Headers(string imageSource, string formAction) => new() {
        ["Content-Security-Policy"] = ContentSecurityPolicy(imageSource, formAction),
        ["X-Frame-Options"] = "SAMEORIGIN",
        ["Cache-Control"] = "no-store",
        ["Referrer-Policy"] = "no-referrer",
        ["X-Content-Type-Options"] = "nosniff",
        ["Content-Type"] = "text/html; charset=utf-8",
        ["Permissions-Policy"] = string.Join(", ", DeniedFeatures.Select(f => f + "=()")),
    };

    /// <summary>A whole page around sanitized body HTML, with the platform stylesheet inlined.</summary>
    public static string Page(string body) =>
        "<!doctype html><html><head><meta charset=\"utf-8\">"
            + "<style>" + AppHtmlPolicy.PlatformCss + "</style>"
            + "</head><body>" + body + "</body></html>";

    /// <summary>
    /// A short notice in place of the app's page, such as when the handler fails. The detail,
    /// if any, is shown below it as preformatted text.
    /// </summary>
    public static string MessagePage(string title, string message, string? detail = null) =>
        Page(
            "<main class=\"app-message\"><h1 class=\"app-heading\">" + WebUtility.HtmlEncode(title) + "</h1>"
                + "<p class=\"app-text-muted\">" + WebUtility.HtmlEncode(message) + "</p>"
                + (string.IsNullOrEmpty(detail)
                    ? ""
                    : "<pre class=\"app-text\">" + WebUtility.HtmlEncode(detail) + "</pre>")
                + "</main>"
        );
}
