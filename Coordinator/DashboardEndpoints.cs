using System.Reflection;

/// <summary>
/// Status page for browsers. The page and its assets contain no machine data: the page script loads /api/v1/catalog
/// with the visitor's Windows credentials, so it shows exactly the folders the visitor may see. Reservation notes are
/// changed through the same API as the app (folder permission check, cross-site browser requests rejected).
/// </summary>
public static class DashboardEndpoints
{
    private static readonly Dictionary<string, (string Resource, string ContentType)> Assets = new(StringComparer.OrdinalIgnoreCase)
    {
        ["dashboard.css"] = ("Dashboard.dashboard.css", "text/css; charset=utf-8"),
        ["dashboard.js"] = ("Dashboard.dashboard.js", "text/javascript; charset=utf-8"),
        ["logo.png"] = ("Dashboard.logo.png", "image/png")
    };

    private const string ContentSecurityPolicy =
        "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; connect-src 'self'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    public static void MapDashboard(this WebApplication app)
    {
        app.MapGet("/", (HttpContext context) => Results.Redirect($"{context.Request.PathBase}/dashboard")).RequireAuthorization();
        // Relative links on the page assume the URL ends in "/dashboard", not "/dashboard/".
        app.MapGet("/dashboard", (HttpContext context) => context.Request.Path.Value?.EndsWith('/') == true
                ? Results.Redirect($"{context.Request.PathBase}/dashboard")
                : Serve(context, "Dashboard.dashboard.html", "text/html; charset=utf-8"))
            .RequireAuthorization();
        app.MapGet("/dashboard/{file}", (string file, HttpContext context) =>
                Assets.TryGetValue(file, out var asset) ? Serve(context, asset.Resource, asset.ContentType) : Results.NotFound())
            .RequireAuthorization();
    }

    private static IResult Serve(HttpContext context, string resource, string contentType)
    {
        var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource);
        if (stream is null)
            return Results.NotFound();
        var headers = context.Response.Headers;
        headers.ContentSecurityPolicy = ContentSecurityPolicy;
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers.CacheControl = "no-cache";
        return Results.Stream(stream, contentType);
    }
}
