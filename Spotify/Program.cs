using Spotify.Components;
using Spotify.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();
builder.Services.AddHttpClient();
builder.Services.AddSingleton<SpotifyApiService>();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseHttpsRedirection();
app.UseAntiforgery();

app.MapGet("/auth/login", (string? clientId, SpotifyApiService spotify) =>
{
    try
    {
        return Results.Redirect(spotify.CreateAuthorizationUrl(clientId ?? string.Empty));
    }
    catch (ArgumentException exception)
    {
        return Results.BadRequest(exception.Message);
    }
});

app.MapGet("/auth/callback", async (string? code, string? state, string? error, SpotifyApiService spotify, CancellationToken cancellationToken) =>
{
    if (!string.IsNullOrWhiteSpace(error))
    {
        return Results.Content($"Spotify-Anmeldung abgebrochen: {error}", "text/plain", statusCode: StatusCodes.Status400BadRequest);
    }

    if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(state))
    {
        return Results.BadRequest("Spotify hat keinen gültigen Anmeldecode zurückgegeben.");
    }

    try
    {
        await spotify.CompleteLoginAsync(code, state, cancellationToken);
        return Results.Redirect("/");
    }
    catch (InvalidOperationException exception)
    {
        return Results.Content(exception.Message, "text/plain", statusCode: StatusCodes.Status400BadRequest);
    }
});

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
