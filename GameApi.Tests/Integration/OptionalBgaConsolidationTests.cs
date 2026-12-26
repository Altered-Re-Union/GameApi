using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using GameApi.Consolidation;
using GameApi.Data;
using GameApi.Tests.TestSupport;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GameApi.Tests.Integration;

public sealed class OptionalBgaConsolidationTests : IAsyncLifetime
{
    private readonly GameApiFactory _baseFactory = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => _baseFactory.DisposeAsync().AsTask();

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task BlankBgaBaseUrl_IdlesConsolidationWorker_LogsOnce_AndServesAllEndpoints(string blankBaseUrl)
    {
        var logs = new RecordingLoggerProvider();
        using var factory = _baseFactory.WithWebHostBuilder(b =>
        {
            b.UseSetting("AlteredBgaApi:BaseUrl", blankBaseUrl);
            b.UseSetting("AlteredBgaApi:ApiKey", "");
            // Explicitly keep Consolidation:Enabled true to verify the worker idles
            // because BaseUrl is blank, not because Consolidation:Enabled was toggled off.
            b.UseSetting("Consolidation:Enabled", "true");
            b.ConfigureLogging(logging => logging.AddProvider(logs));
        });

        var client = factory.CreateClient();
        var worker = factory.Services.GetServices<IHostedService>().OfType<ConsolidationWorker>().Single();
        await (worker.ExecuteTask ?? Task.CompletedTask);

        Assert.True(worker.ExecuteTask?.IsCompletedSuccessfully ?? true);
        var disabledLogs = logs.Entries
            .Where(e => e.Level == LogLevel.Information
                && e.Message.Contains("AlteredBgaApi:BaseUrl", StringComparison.Ordinal)
                && e.Message.Contains("disabled", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Single(disabledLogs);
        Assert.DoesNotContain(logs.Entries, e => e.Level >= LogLevel.Error);

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz")).StatusCode);

        var reader = factory.CreateClient();
        reader.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", JwtTokenHelper.GenerateToken());
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/tournaments")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync("/api/tournaments/modes")).StatusCode);

        var deckApi = factory.CreateClient();
        deckApi.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _baseFactory.DeckApiKey);
        Assert.Equal(HttpStatusCode.OK, (await deckApi.GetAsync("/api/tournament-decks")).StatusCode);

        var lobby = factory.CreateClient();
        lobby.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _baseFactory.LobbyApiKey);
        Assert.Equal(HttpStatusCode.OK, (await lobby.GetAsync("/api/archives")).StatusCode);
    }

    [Fact]
    public async Task UnsetBgaBaseUrl_IdlesConsolidationWorker_AndStartsCleanly()
    {
        var logs = new RecordingLoggerProvider();
        await using var factory = new UnsetBgaGameApiFactory(logs);

        var client = factory.CreateClient();
        var worker = factory.Services.GetServices<IHostedService>().OfType<ConsolidationWorker>().Single();
        await (worker.ExecuteTask ?? Task.CompletedTask);

        Assert.Null(factory.Services.GetRequiredService<IConfiguration>()["AlteredBgaApi:BaseUrl"]);
        Assert.True(worker.ExecuteTask?.IsCompletedSuccessfully ?? true);
        Assert.Single(logs.Entries, e => e.Level == LogLevel.Information
            && e.Message.Contains("AlteredBgaApi:BaseUrl", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Entries, e => e.Level >= LogLevel.Error);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz")).StatusCode);
    }

    [Fact]
    public async Task DisabledConsolidationOption_ExitsSilentlyWithoutDisabledBaseUrlLog()
    {
        var logs = new RecordingLoggerProvider();
        using var factory = _baseFactory.WithWebHostBuilder(b =>
        {
            b.ConfigureLogging(logging => logging.AddProvider(logs));
        });

        var client = factory.CreateClient();
        var worker = factory.Services.GetServices<IHostedService>().OfType<ConsolidationWorker>().Single();
        await (worker.ExecuteTask ?? Task.CompletedTask);

        Assert.DoesNotContain(logs.Entries, e => e.Message.Contains("AlteredBgaApi:BaseUrl", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Entries, e => e.Level >= LogLevel.Error);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz")).StatusCode);
    }

    private sealed class UnsetBgaGameApiFactory(ILoggerProvider loggerProvider) : WebApplicationFactory<Program>
    {
        private readonly string _dbName = Guid.NewGuid().ToString();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.Sources.Clear();
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:gameapidb"] = "Host=localhost;Database=unused",
                    ["Deckfmt:ManifestUrl"] = "",
                    ["Keycloak:TestSigningKey"] = JwtTokenHelper.TestSigningKey,
                    ["Consolidation:Enabled"] = "true",
                });
            });
            builder.ConfigureLogging(logging => logging.AddProvider(loggerProvider));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<GameApiDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<GameApiDbContext>>();
                services.AddDbContext<GameApiDbContext>(options => options.UseInMemoryDatabase(_dbName));
            });
        }
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new RecordingLogger(Entries);

        public void Dispose() { }

        private sealed class RecordingLogger(ConcurrentQueue<(LogLevel Level, string Message)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                entries.Enqueue((logLevel, formatter(state, exception)));
        }
    }
}
