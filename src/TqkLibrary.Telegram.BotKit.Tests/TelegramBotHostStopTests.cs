using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace TqkLibrary.Telegram.BotKit.Tests;

public sealed class StopHostHolder
{
    public TelegramBotHost? Host;
    public readonly TaskCompletionSource<bool> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public class StopFromHandlerCommand(StopHostHolder holder) : CommandModule
{
    [TelegramCommand("stop")]
    public async Task Stop()
    {
        await holder.Host!.StopAsync();
        holder.Done.TrySetResult(true);
    }
}

[TestClass]
public class TelegramBotHostStopTests
{
    // Fake Telegram: getMe/deleteWebhook succeed, the first getUpdates delivers "/stop",
    // later getUpdates block until cancelled (long-polling).
    sealed class FakeTelegramHandler : HttpMessageHandler
    {
        int _updatesCalls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string path = request.RequestUri!.AbsolutePath;
            string json;
            if (path.EndsWith("/getMe", StringComparison.OrdinalIgnoreCase))
                json = """{"ok":true,"result":{"id":1,"is_bot":true,"first_name":"b","username":"mybot"}}""";
            else if (path.EndsWith("/getUpdates", StringComparison.OrdinalIgnoreCase))
            {
                if (Interlocked.Increment(ref _updatesCalls) == 1)
                    json = """{"ok":true,"result":[{"update_id":1,"message":{"message_id":1,"date":0,"chat":{"id":555,"type":"private"},"from":{"id":777,"is_bot":false,"first_name":"u"},"text":"/stop"}}]}""";
                else
                {
                    await Task.Delay(Timeout.Infinite, ct);
                    json = """{"ok":true,"result":[]}""";
                }
            }
            else
                json = """{"ok":true,"result":true}""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        }
    }

    [TestMethod]
    public async Task StopAsync_CalledFromOwnHandler_DoesNotDeadlock()
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>));
        services.AddMemoryCache();
        services.AddSingleton<StopHostHolder>();
        services.AddScoped<StopFromHandlerCommand>();
        services.AddScoped<UpdateContextHolder>();
        services.AddScoped<IUpdateContext>(sp => sp.GetRequiredService<UpdateContextHolder>());
        IServiceProvider sp = services.BuildServiceProvider();
        var holder = sp.GetRequiredService<StopHostHolder>();
        var registry = ModuleActionRegistry.ForTests(typeof(StopFromHandlerCommand));

        var host = new TelegramBotHost(
            "123:fake", webhookUrl: null, webhookPath: null, sp, registry,
            NullLoggerFactory.Instance, new HttpClient(new FakeTelegramHandler()));
        holder.Host = host;

        await host.StartAsync();
        await holder.Done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(host.IsRunning);

        // The lifecycle lock must have been released: a further stop and a restart must not hang.
        await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await host.DisposeAsync();
    }
}
