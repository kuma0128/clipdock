// Shared build machines exhaust GitHub's anonymous request limit; a token from the environment is sent to api.github.com
// only, as the Mac's engine check does.
internal sealed class GitHubToken(string? token) : DelegatingHandler(new HttpClientHandler())
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (token is { Length: > 0 } && request.RequestUri is { Scheme: "https", Host: "api.github.com" })
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return base.SendAsync(request, cancellationToken);
    }
}
