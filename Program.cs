using AlteredBgaApi.Deckfmt;
using GameApi.Archives;
using Microsoft.Extensions.DependencyInjection.Extensions;
using GameApi.Consolidation;
using GameApi.Data;
using GameApi.GameSync;
using GameApi.Security;
using GameApi.Tournaments;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<GameApiDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("gameapidb")
        ?? throw new InvalidOperationException("ConnectionStrings:gameapidb is not configured.")));

// The consolidation worker's only outbound dependency: altered-bga-api's raw
// game feed. BaseUrl is optional: when blank/unset (e.g. local dev without
// altered-bga-api), ConsolidationWorker logs once and exits cleanly without
// creating this client. This is a plain API key (AlteredBgaApi:ApiKey,
// matching bga-api's own ApiKeys:GameSync) -- bga-api authenticates every
// internal consumer with its own static secret, not AlteredAuth.
builder.Services.AddHttpClient(GameSyncClientRegistration.HttpClientName, (sp, client) =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var bgaApiBaseUrl = config["AlteredBgaApi:BaseUrl"]?.Trim();
    if (string.IsNullOrEmpty(bgaApiBaseUrl))
    {
        throw new InvalidOperationException("AlteredBgaApi:BaseUrl is not configured.");
    }

    var bgaApiKey = config["AlteredBgaApi:ApiKey"]
        ?? throw new InvalidOperationException("AlteredBgaApi:ApiKey is not configured.");
    GameSyncClientRegistration.Configure(client, bgaApiBaseUrl, bgaApiKey);
});

// Deckfmt tables published by CardApi (Deckfmt:ManifestUrl): new sets without a redeploy. See DeckfmtTablesRefresher.
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddSingleton(DeckfmtTables.Shared);
builder.Services.AddHttpClient(nameof(DeckfmtTablesRefresher), c => c.Timeout = TimeSpan.FromSeconds(builder.Configuration.GetValue("Deckfmt:TimeoutSeconds", 15)));
builder.Services.AddSingleton<DeckfmtTablesRefresher>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DeckfmtTablesRefresher>());
builder.Services.Configure<ConsolidationOptions>(
    builder.Configuration.GetSection(ConsolidationOptions.SectionName));
builder.Services.AddHostedService<ConsolidationWorker>();

// Altered Arena game archives (Archives/ArchivesHandler.cs): one object per game in the archive store
// (Archives:Storage = s3 on preprod/prod, filesystem on a developer's machine), its metadata in the
// database. Left empty, the archive routes answer 503 rather than the service failing to start.
builder.Services.Configure<ArchiveStorageOptions>(builder.Configuration.GetSection(ArchiveStorageOptions.SectionName));
builder.Services.AddSingleton<IArchiveStore>(sp =>
    ArchiveStorageRegistration.Create(sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<ArchiveStorageOptions>>().Value));

// GameApi's own /api/* routes (below) are gated on an AlteredAuth (Keycloak)
// bearer token carrying the "bga-game-history" scope, not an API key -- this
// is the surface a website/other reader calls, so it goes through the same
// user-facing identity provider as the rest of the ecosystem rather than a
// shared secret. Keycloak:Authority drives standard OIDC discovery/JWKS
// validation (RS256) for real deployments.
//
// Keycloak:TestSigningKey is test-only (never set in Development/Production
// config): when present, it replaces JWKS discovery with a fixed symmetric
// key so tests validate a locally-signed token without a network call to a
// live Keycloak -- see GameApi.Tests.TestSupport.JwtTokenHelper.
var keycloakAuthority = builder.Configuration["Keycloak:Authority"];
var testSigningKey = builder.Configuration["Keycloak:TestSigningKey"];
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        if (!string.IsNullOrEmpty(testSigningKey))
        {
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = false,
                ValidateAudience = false,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes(testSigningKey)),
            };
        }
        else
        {
            options.Authority = keycloakAuthority;
            options.RequireHttpsMetadata = !builder.Environment.IsDevelopment();
            // Keycloak access tokens carry no audience for this API today (no
            // dedicated client/audience mapper) -- the "bga-game-history"
            // scope check below is what actually gates access.
            options.TokenValidationParameters = new TokenValidationParameters { ValidateAudience = false };
        }
    });
builder.Services.AddAuthorizationBuilder()
    .AddPolicy("BgaGameHistory", policy => policy.RequireAssertion(
        ctx => BgaJwtAuth.HasScope(ctx.User, "bga-game-history")));

var app = builder.Build();

// Build the archive store now: a misconfigured Archives section stops the service at startup instead of
// failing the game server's first upload. An empty Archives:Storage is not an error (the routes answer 503).
app.Services.GetRequiredService<IArchiveStore>();

app.UseAuthentication();
app.UseAuthorization();

// POST .../adjustment (below) is a privileged action -- correcting a
// player's recorded wins/losses -- so it's gated on its own dedicated API
// key rather than the "bga-game-history" scope every reader holds. Read
// access and "may rewrite results" are different rights.
var adjustmentApiKey = app.Configuration["ApiKeys:Adjustment"];

// GET /api/tournament-decks (below) is a service-to-service feed for DeckApi,
// not a reader-facing route: its own static key, same per-consumer convention
// as ApiKeys:Adjustment. Empty/missing config fails closed (always 401).
var deckApiKey = app.Configuration["ApiKeys:DeckApi"];

// The nextgen-rust game server stores an archive when a game ends (POST /api/archives) and loads one
// to replay it (GET /api/archives/{gameId}): its own static key, same per-consumer convention.
// Empty/missing config fails closed (always 401).
var gameServerApiKey = app.Configuration["ApiKeys:GameServer"];

// GET /api/archives (below) is for the lobby (MatchMaking), which decides who may see which game -- a
// player of it, a tournament's owner, an admin -- and has the game server load the replay. GameApi
// holds no such rule: its own key, fails closed while unset.
var lobbyApiKey = app.Configuration["ApiKeys:Lobby"];

app.MapGet("/healthz", () => Results.Ok());

app.MapGet("/api/tournaments", (GameApiDbContext db, [AsParameters] TournamentsQuery query, CancellationToken cancellationToken) =>
    TournamentsHandler.IndexAsync(db, query, cancellationToken))
    .RequireAuthorization("BgaGameHistory");

app.MapGet("/api/tournaments/modes", (GameApiDbContext db, CancellationToken cancellationToken) =>
    TournamentsHandler.ModesAsync(db, cancellationToken))
    .RequireAuthorization("BgaGameHistory");

app.MapGet("/api/tournaments/{tournamentParentId:long}/players", (
    GameApiDbContext db, long tournamentParentId, CancellationToken cancellationToken) =>
    TournamentsHandler.PlayersAsync(db, tournamentParentId, cancellationToken))
    .RequireAuthorization("BgaGameHistory");

app.MapPost("/api/tournaments/{tournamentParentId:long}/players/{bgaUserId}/adjustment", async (
    HttpContext httpContext, GameApiDbContext db, long tournamentParentId, string bgaUserId,
    AdjustmentRequest? request, CancellationToken cancellationToken) =>
{
    if (!ApiKeyAuth.Matches(PresentedBearerKey(httpContext), adjustmentApiKey))
    {
        return Results.Unauthorized();
    }

    return await AdjustmentHandler.HandleAsync(db, tournamentParentId, bgaUserId, request, cancellationToken);
});

app.MapGet("/api/tournament-decks", async (
    HttpContext httpContext, GameApiDbContext db, [AsParameters] TournamentDecksQuery query, CancellationToken cancellationToken) =>
{
    if (!ApiKeyAuth.Matches(PresentedBearerKey(httpContext), deckApiKey))
    {
        return Results.Unauthorized();
    }

    return await TournamentDecksHandler.HandleAsync(db, query, cancellationToken);
});

app.MapPost("/api/archives", async (
    HttpContext httpContext, GameApiDbContext db, IArchiveStore store,
    Microsoft.Extensions.Options.IOptions<ArchiveStorageOptions> options, TimeProvider time, ILoggerFactory loggerFactory,
    CancellationToken cancellationToken) =>
{
    if (!ApiKeyAuth.Matches(PresentedBearerKey(httpContext), gameServerApiKey))
    {
        return Results.Unauthorized();
    }

    return await ArchivesHandler.UploadAsync(httpContext, db, store, options, time, loggerFactory, cancellationToken);
});

app.MapGet("/api/archives", async (
    HttpContext httpContext, GameApiDbContext db, IArchiveStore store,
    [AsParameters] ArchivesQuery query, CancellationToken cancellationToken) =>
{
    if (!ApiKeyAuth.Matches(PresentedBearerKey(httpContext), lobbyApiKey))
    {
        return Results.Unauthorized();
    }

    return await ArchivesHandler.ListAsync(db, store, query, cancellationToken);
});

app.MapGet("/api/archives/{gameId}", async (
    HttpContext httpContext, GameApiDbContext db, IArchiveStore store, string gameId,
    ILoggerFactory loggerFactory, CancellationToken cancellationToken) =>
{
    if (!ApiKeyAuth.Matches(PresentedBearerKey(httpContext), gameServerApiKey))
    {
        return Results.Unauthorized();
    }

    return await ArchivesHandler.DownloadAsync(db, store, gameId, loggerFactory, cancellationToken);
});

app.Run();

static string? PresentedBearerKey(HttpContext httpContext)
{
    const string bearerPrefix = "Bearer ";
    var header = httpContext.Request.Headers.Authorization.ToString();
    return header.StartsWith(bearerPrefix, StringComparison.Ordinal) ? header[bearerPrefix.Length..] : null;
}

// Makes the top-level statements' implicit Program class public so
// WebApplicationFactory<Program> can host it from GameApi.Tests.
public partial class Program;
