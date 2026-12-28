using MarketplaceHub.Api.Common;

namespace MarketplaceHub.Api.Settings;

// The release notes written for the installation's owner alone ("Kime: Sahip", src/MarketplaceHub.Web/release-notes) are a file of the web
// image, /owner/release-notes.json. Caddy asks this address before it sends the file (deploy/caddy, forward_auth) and passes a refusal on,
// so the notes reach the installation's own workspace and nobody else; the ones for everyone are an open file.
//   GET /api/v1/release-notes/owner   204: the caller may read them; 401 without a session, 403 in another workspace
public static class ReleaseNotesEndpoints
{
    public static IEndpointRouteBuilder MapReleaseNotesEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/release-notes/owner", () => Results.NoContent()).RequireGate(ApiGate.SignedIn).RequireHostWorkspace().Produces(StatusCodes.Status204NoContent);
        return endpoints;
    }
}
