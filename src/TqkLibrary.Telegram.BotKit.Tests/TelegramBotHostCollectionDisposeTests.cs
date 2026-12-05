using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace TqkLibrary.Telegram.BotKit.Tests;

[TestClass]
public class TelegramBotHostCollectionDisposeTests
{
    // Fake Telegram: getUpdates long-polls until cancelled and is counted while active.
    sealed class FakeTelegramHandler : HttpMessageHandler
    {
        int _activePolls;
        public int ActivePolls => Volatile.Read(ref _activePolls);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string path = request.RequestUri!.AbsolutePath;
            string json = """{"ok":true,"result":true}""";
            if (path.EndsWith("/getMe", StringComparison.OrdinalIgnoreCase))
                json = """{"ok":true,"result":{"id":1,"is_bot":true,"first_name":"b","username":"mybot"}}""";
            else if (path.EndsWith("/getUpdates", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref _activePolls);
                try { await Task.Delay(Timeout.Infinite, ct); }
                finally { Interlocked.Decrement(ref _activePolls); }
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        }
    }

    [TestMethod]
    public async Task DisposeAsync_DuringStart_DoesNotLeaveOrphanHost()
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(Microsoft.Extensions.Logging.ILogger<>), typeof(NullLogger<>));
        IServiceProvider sp = services.BuildServiceProvider();
        var fake = new FakeTelegramHandler();
        var collection = new TelegramBotHostCollection(
            sp, ModuleActionRegistry.ForTests(), NullLoggerFactory.Instance, new DefaultBotWebhookPathResolver())
        {
            TestHttpClient = new HttpClient(fake),
        };
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        collection.AfterHostStartedHook = async () => { started.TrySetResult(true); await gate.Task; };

        Task<TelegramBotHost> start = collection.AddAndStartPollingAsync("123:fake");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5)); // host is live, not yet registered

        ValueTask dispose = collection.DisposeAsync(); // cancels the lifetime token while the start is in flight
        gate.SetResult(true);
        await dispose.AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        try { await start.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) { /* expected: the start was aborted by dispose */ }

        Assert.IsFalse(collection.Contains("123:fake"));
        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (fake.ActivePolls > 0 && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        Assert.AreEqual(0, fake.ActivePolls, "A polling loop is still running after the collection was disposed.");
    }
}
