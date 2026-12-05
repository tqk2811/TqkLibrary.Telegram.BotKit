using System.Globalization;
using TqkLibrary.Telegram.BotKit.Binding;
using TqkLibrary.Telegram.BotKit.Handlers;
using TqkLibrary.Telegram.BotKit.Middleware;

namespace TqkLibrary.Telegram.BotKit
{
    /// <summary>
    /// Dispatcher: receives an update → finds the action → binds parameters → invokes the module.
    /// Each <see cref="TelegramBotHost"/> creates its own instance.
    /// </summary>
    public sealed class BotUpdateDispatcher : IUpdateHandler
    {
        Task IUpdateHandler.HandleUpdateAsync(ITelegramBotClient bot, Update update, CancellationToken ct)
            => HandleUpdateAsync(bot, update, ct);
        Task IUpdateHandler.HandleErrorAsync(ITelegramBotClient bot, Exception ex, HandleErrorSource source, CancellationToken ct)
            => HandleErrorAsync(bot, ex, source, ct);

        readonly TelegramBotClient _bot;
        readonly string _botToken;
        readonly long _botId;
        // Bot's own @username (from GetMe). Used to drop "/cmd@OtherBot" in groups; null = accept any mention.
        readonly string? _botUsername;
        readonly IServiceProvider _serviceProvider;
        readonly ModuleActionRegistry _registry;
        readonly ILoggerFactory _loggerFactory;
        readonly ILogger<BotUpdateDispatcher> _logger;
        readonly TelegramBotKitOptions? _options;
        // Built once at construction from _options.Middlewares. Per dispatch we just invoke
        // _pipeline(ctx) — the chain is closed over the captured terminal delegate.
        readonly BotRequestDelegate _pipeline;
        // 0 = not yet warned, 1 = warned. Set via Interlocked so the warning fires exactly once
        // per dispatcher even under concurrent updates.
        int _warnedMissingRoutingAccessor;
        // Per-chat lock: serialize updates for the same chatId so user state mutations stay atomic.
        // Refcounted so the entry is removed (and SemaphoreSlim disposed) once the last waiter releases —
        // bounded memory regardless of how many distinct chats a long-running bot ever sees.
        readonly ConcurrentDictionary<long, ChatLockEntry> _chatLocks = new();

        internal BotUpdateDispatcher(
            TelegramBotClient bot,
            string botToken,
            long botId,
            IServiceProvider serviceProvider,
            ModuleActionRegistry registry,
            ILoggerFactory loggerFactory,
            string? botUsername = null)
        {
            _bot = bot;
            _botUsername = botUsername;
            _botToken = botToken;
            _botId = botId;
            _serviceProvider = serviceProvider;
            _registry = registry;
            _loggerFactory = loggerFactory;
            _logger = loggerFactory.CreateLogger<BotUpdateDispatcher>();
            _options = serviceProvider.GetService<TelegramBotKitOptions>();
            _pipeline = BuildPipeline(_options?.Middlewares);
        }

        /// <summary>
        /// Compose the user-registered middleware list into a single delegate, with
        /// <see cref="TerminalDispatchAsync"/> as the innermost stage. Built once per
        /// dispatcher — pipeline shape is immutable after registration.
        /// </summary>
        BotRequestDelegate BuildPipeline(IReadOnlyList<Func<BotMiddlewareContext, BotRequestDelegate, Task>>? middlewares)
        {
            BotRequestDelegate next = TerminalDispatchAsync;
            if (middlewares is null || middlewares.Count == 0) return next;
            // Iterate right-to-left so the FIRST registered middleware ends up outermost
            // (it sees the full pipeline below it — matches ASP.NET Core convention).
            for (int i = middlewares.Count - 1; i >= 0; i--)
            {
                var mw = middlewares[i];
                BotRequestDelegate localNext = next;
                next = ctx => mw(ctx, localNext);
            }
            return next;
        }

        internal async Task HandleUpdateAsync(ITelegramBotClient _, Update update, CancellationToken cancellationToken)
        {
            try
            {
                if (update.Type == UpdateType.Message && update.Message?.From is not null)
                    await OnMessageAsync(update, cancellationToken);
                else if (update.Type == UpdateType.CallbackQuery && update.CallbackQuery is not null)
                    await OnCallbackQueryAsync(update, cancellationToken);
                else
                    _logger.LogDebug("Bot {BotId}: unhandled update type {Type}", _botId, update.Type);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Bot {BotId}: unhandled exception in HandleUpdateAsync", _botId);
            }
        }

        internal Task HandleErrorAsync(ITelegramBotClient _, Exception exception, HandleErrorSource source, CancellationToken cancellationToken)
        {
            _logger.LogError(exception, "Bot {BotId}: polling error [{Source}]", _botId, source);
            return Task.CompletedTask;
        }

        async Task OnMessageAsync(Update update, CancellationToken cancellationToken)
        {
            Message message = update.Message!;
            long chatId = message.Chat.Id;
            long telegramUserId = message.From!.Id;
            string? telegramUsername = message.From.Username;

            using IDisposable _ = await AcquireChatLockOrNoopAsync(chatId, cancellationToken);

            await using AsyncServiceScope scope = _serviceProvider.CreateAsyncScope();
            PopulateUpdateContext(scope, chatId, telegramUserId);
            await BootstrapChatStatesAsync(scope.ServiceProvider, cancellationToken);
            ApplyCulture(scope.ServiceProvider);

            BotMiddlewareContext mwCtx = new()
            {
                Services = scope.ServiceProvider,
                Bot = _bot,
                BotId = _botId,
                BotToken = _botToken,
                Update = update,
                UpdateType = UpdateType.Message,
                Message = message,
                ChatId = chatId,
                TelegramUserId = telegramUserId,
                TelegramUsername = telegramUsername,
                Logger = _logger,
                CancellationToken = cancellationToken,
            };
            await _pipeline(mwCtx);
        }

        async Task OnCallbackQueryAsync(Update update, CancellationToken cancellationToken)
        {
            CallbackQuery callbackQuery = update.CallbackQuery!;
            long telegramUserId = callbackQuery.From.Id;
            string? telegramUsername = callbackQuery.From.Username;
            // Inline-mode callbacks (button on a message sent into another chat via the bot's
            // inline query — identified by InlineMessageId, not Message) carry no Chat object.
            // Fall back to the user's id so ChatId/lock-key still have a stable, per-conversation
            // value the handler code can rely on.
            long chatId = callbackQuery.Message?.Chat.Id ?? telegramUserId;

            using IDisposable _ = await AcquireChatLockOrNoopAsync(chatId, cancellationToken);

            await using AsyncServiceScope scope = _serviceProvider.CreateAsyncScope();
            PopulateUpdateContext(scope, chatId, telegramUserId);
            await BootstrapChatStatesAsync(scope.ServiceProvider, cancellationToken);
            ApplyCulture(scope.ServiceProvider);

            BotMiddlewareContext mwCtx = new()
            {
                Services = scope.ServiceProvider,
                Bot = _bot,
                BotId = _botId,
                BotToken = _botToken,
                Update = update,
                UpdateType = UpdateType.CallbackQuery,
                CallbackQuery = callbackQuery,
                ChatId = chatId,
                TelegramUserId = telegramUserId,
                TelegramUsername = telegramUsername,
                Logger = _logger,
                CancellationToken = cancellationToken,
            };

            try
            {
                await _pipeline(mwCtx);
            }
            finally
            {
                // Auto-answer fires even if middleware short-circuited or threw — the Telegram
                // client otherwise keeps the spinner forever. Exceptions inside middleware that
                // escaped the user's error handler still bubble out of _pipeline; HandleUpdateAsync
                // catches them, but we run this finally first so the spinner clears regardless.
                if (_options?.AutoAnswerCallback ?? true)
                    await TryAutoAnswerCallbackAsync(callbackQuery.Id, cancellationToken);
            }
        }

        /// <summary>
        /// Terminal stage of the middleware pipeline — invokes <c>OnUserInteractionAsync</c>
        /// (if configured) then routes to the appropriate dispatch path. Built once per
        /// dispatcher; the closed-over <see cref="_pipeline"/> calls into here last.
        /// </summary>
        async Task TerminalDispatchAsync(BotMiddlewareContext ctx)
        {
            IServiceProvider services = ctx.Services;
            CancellationToken cancellationToken = ctx.CancellationToken;

            if (_options?.OnUserInteractionAsync is not null)
                await _options.OnUserInteractionAsync(services, ctx.TelegramUserId, ctx.TelegramUsername, cancellationToken);

            ModuleContext modCtx = CreateContext(services, ctx.ChatId, ctx.TelegramUserId, loggerType: typeof(BotUpdateDispatcher));

            if (ctx.UpdateType == UpdateType.Message && ctx.Message is not null)
                await DispatchMessageTerminalAsync(services, modCtx, ctx.Update, ctx.Message, cancellationToken);
            else if (ctx.UpdateType == UpdateType.CallbackQuery && ctx.CallbackQuery is not null)
                await DispatchCallbackTerminalAsync(services, modCtx, ctx.Update, ctx.CallbackQuery, cancellationToken);
        }

        async Task DispatchMessageTerminalAsync(IServiceProvider services, ModuleContext ctx, Update update, Message message, CancellationToken cancellationToken)
        {
            string? text = message.Text?.Trim();
            if (text is { Length: > 0 } && text[0] == '/')
            {
                ParseCommand(text, out string commandName, out string? commandArgs, out string? botMention);
                if (commandName.Length == 0)
                {
                    // Malformed leading '/' (e.g. "/   abc" or "/@bot abc"): swallow at debug
                    // level instead of letting DispatchCommand emit a misleading "/ not found" warning.
                    _logger.LogDebug("Bot {BotId}: ignoring malformed command text '{Text}'", _botId, text);
                    return;
                }
                // "/cmd@OtherBot" in a group is addressed to another bot — Telegram usernames are
                // case-insensitive, so compare with OrdinalIgnoreCase.
                if (botMention is not null
                    && _botUsername is not null
                    && !string.Equals(botMention, _botUsername, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogDebug("Bot {BotId}: ignoring /{Command} addressed to @{Mention}", _botId, commandName, botMention);
                    return;
                }
                await DispatchCommandAsync(services, ctx, commandName, commandArgs, update, message, cancellationToken);
                return;
            }

            // Routing key lives in the user-defined chat-state, exposed through IRoutingStateAccessor
            // when AddBotKitChatState<T>(opts.MapPendingInputKey(...)) was wired. When the accessor
            // isn't registered, [OnUserInput] is silently disabled and we fall through to regex —
            // warn (once per dispatcher) so the misconfiguration is visible instead of "my handler
            // never fires" debugging.
            IRoutingStateAccessor? routingAccessor = services.GetService<IRoutingStateAccessor>();
            if (routingAccessor is null
                && _registry.HasUserInputHandlers
                && Interlocked.Exchange(ref _warnedMissingRoutingAccessor, 1) == 0)
            {
                _logger.LogWarning(
                    "Bot {BotId}: [OnUserInput] handlers are registered but no IRoutingStateAccessor is available. " +
                    "Call AddBotKitChatState<T>() with MapPendingInputKey(...) (or inherit BotKitChatStateBase) so the " +
                    "framework can read the routing key. [OnUserInput] handlers will not fire until this is fixed.",
                    _botId);
            }
            string? pendingKey = routingAccessor?.PendingInputKey;
            if (!string.IsNullOrWhiteSpace(pendingKey))
                await DispatchUserInputAsync(services, ctx, pendingKey, update, message, cancellationToken);
            else if (!string.IsNullOrWhiteSpace(text))
                await DispatchRegexAsync(services, ctx, text, update, message, cancellationToken);
        }

        async Task DispatchCallbackTerminalAsync(IServiceProvider services, ModuleContext ctx, Update update, CallbackQuery callbackQuery, CancellationToken cancellationToken)
        {
            string data = callbackQuery.Data ?? "";
            var match = _registry.MatchInlineButton(data);
            if (match is null)
            {
                _logger.LogWarning("Bot {BotId}: no inline handler for callback '{Data}'", _botId, data);
                return;
            }

            ActionDescriptor desc = match.Value.descriptor;
            ModuleContext actionCtx = ctx with
            {
                // Re-wrap the logger by module type so logs report the correct category.
                Logger = (ILogger)services.GetRequiredService(typeof(ILogger<>).MakeGenericType(desc.ModuleType))
            };
            var updCtx = new UpdateContext
            {
                Module = actionCtx,
                Update = update,
                UpdateType = UpdateType.CallbackQuery,
                CallbackQuery = callbackQuery,
                RouteValues = match.Value.values,
                CancellationToken = cancellationToken,
            };
            await ModuleActionInvoker.InvokeAsync(desc, services, updCtx);
        }

        /// <summary>
        /// Best-effort auto-answer for the callback query — stops the Telegram client's spinner.
        /// Catches ApiRequestException for the case where the handler already answered manually
        /// (a second answer throws "query is too old").
        /// </summary>
        async Task TryAutoAnswerCallbackAsync(string callbackId, CancellationToken cancellationToken)
        {
            try
            {
                await _bot.AnswerCallbackQuery(callbackId, cancellationToken: cancellationToken);
            }
            catch (global::Telegram.Bot.Exceptions.ApiRequestException ex)
            {
                _logger.LogDebug(ex, "Bot {BotId}: auto-answer callback skipped (already answered)", _botId);
            }
        }

        /// <summary>
        /// Per-update entry point that respects <see cref="TelegramBotKitOptions.PerChatSerialize"/>:
        /// returns a real chat lock when serialization is on (default), or a no-op disposable when
        /// the user has explicitly opted out for stateless handlers.
        /// </summary>
        Task<IDisposable> AcquireChatLockOrNoopAsync(long chatId, CancellationToken cancellationToken)
            => (_options?.PerChatSerialize ?? true)
                ? AcquireChatLockAsync(chatId, cancellationToken)
                : Task.FromResult<IDisposable>(NoopDisposable.Instance);

        sealed class NoopDisposable : IDisposable
        {
            public static readonly NoopDisposable Instance = new();
            public void Dispose() { }
        }

        /// <summary>
        /// Acquire the per-chat lock and return a releaser that frees the slot when disposed.
        /// Refcounted: when the last holder disposes its releaser, the entry is removed from
        /// <see cref="_chatLocks"/> and the underlying <see cref="SemaphoreSlim"/> is disposed,
        /// so memory grows with concurrent in-flight chats — not with lifetime distinct chats.
        /// </summary>
        internal async Task<IDisposable> AcquireChatLockAsync(long chatId, CancellationToken cancellationToken)
        {
            ChatLockEntry entry;
            // Loop handles the race where a releaser marks the entry Removed between our GetOrAdd
            // and our refcount increment — we discard that stale entry and re-add a fresh one.
            while (true)
            {
                entry = _chatLocks.GetOrAdd(chatId, static _ => new ChatLockEntry());
                lock (entry)
                {
                    if (entry.Removed) continue;
                    entry.RefCount++;
                    break;
                }
            }

            try
            {
                await entry.Semaphore.WaitAsync(cancellationToken);
            }
            catch
            {
                ReleaseChatLockRef(chatId, entry);
                throw;
            }
            return new ChatLockReleaser(this, chatId, entry);
        }

        void ReleaseChatLockRef(long chatId, ChatLockEntry entry)
        {
            bool removeNow;
            lock (entry)
            {
                entry.RefCount--;
                removeNow = entry.RefCount == 0;
                if (removeNow) entry.Removed = true;
            }
            if (removeNow)
            {
                // KeyValuePair overload of TryRemove ensures we don't drop a fresh entry that a
                // concurrent acquirer may have just installed under the same key. On netstandard2.0
                // that overload is missing — fall back to the ICollection.Remove implementation
                // ConcurrentDictionary provides, which has the same compare-then-remove semantics.
#if NET5_0_OR_GREATER
                _chatLocks.TryRemove(new KeyValuePair<long, ChatLockEntry>(chatId, entry));
#else
                ((ICollection<KeyValuePair<long, ChatLockEntry>>)_chatLocks)
                    .Remove(new KeyValuePair<long, ChatLockEntry>(chatId, entry));
#endif
                entry.Semaphore.Dispose();
            }
        }

        /// <summary>Test-visible: number of live per-chat lock entries — for verifying refcount cleanup.</summary>
        internal int ChatLockEntryCount => _chatLocks.Count;

        sealed class ChatLockEntry
        {
            public readonly SemaphoreSlim Semaphore = new(1, 1);
            // RefCount and Removed are mutated under lock(this).
            public int RefCount;
            public bool Removed;
        }

        sealed class ChatLockReleaser : IDisposable
        {
            readonly BotUpdateDispatcher _owner;
            readonly long _chatId;
            readonly ChatLockEntry _entry;
            int _disposed;

            public ChatLockReleaser(BotUpdateDispatcher owner, long chatId, ChatLockEntry entry)
            {
                _owner = owner;
                _chatId = chatId;
                _entry = entry;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                // Release before refcount-decrement so any waiter wakes up; the waiter itself
                // already incremented refcount, so the entry won't be removed/disposed under it.
                _entry.Semaphore.Release();
                _owner.ReleaseChatLockRef(_chatId, _entry);
            }
        }

        async Task DispatchCommandAsync(IServiceProvider services, ModuleContext ctx, string name, string? commandArgs, Update update, Message message, CancellationToken cancellationToken)
        {
            ActionDescriptor? desc = _registry.FindCommand(name);
            if (desc is null)
            {
                _logger.LogWarning("Bot {BotId}: no handler for /{Command}", _botId, name);
                return;
            }
            await InvokeAsync(desc, services, ctx, update, UpdateType.Message, message, callbackQuery: null, routeValues: null, commandArgs, cancellationToken);
        }

        /// <summary>
        /// Parses <c>/start@bot abc</c> → commandName="start", commandArgs="abc".
        /// Strips the <c>@botname</c> mention from the name. Args is the part after the first whitespace
        /// (with leading whitespace trimmed); null when there are no args.
        /// </summary>
        internal static void ParseCommand(string text, out string commandName, out string? commandArgs)
            => ParseCommand(text, out commandName, out commandArgs, out _);

        /// <inheritdoc cref="ParseCommand(string, out string, out string?)"/>
        /// <param name="botMention">The <c>botname</c> after '@' in the command head, or null when absent.</param>
        internal static void ParseCommand(string text, out string commandName, out string? commandArgs, out string? botMention)
        {
            string raw = text.TrimStart('/');
            // Telegram users often put a newline (or tab) right after the command; split on any
            // whitespace, not just ' ', so "/cmd" + newline + payload still resolves to "cmd".
            int spaceIdx = -1;
            for (int i = 0; i < raw.Length; i++)
            {
                if (char.IsWhiteSpace(raw[i])) { spaceIdx = i; break; }
            }
            string head = spaceIdx < 0 ? raw : raw[..spaceIdx];
            int atIdx = head.IndexOf('@');
            commandName = atIdx < 0 ? head : head[..atIdx];
            // "/cmd@" (empty mention) is treated as no mention rather than a mention of some other bot.
            botMention = atIdx < 0 || atIdx == head.Length - 1 ? null : head[(atIdx + 1)..];
            if (spaceIdx < 0)
            {
                commandArgs = null;
            }
            else
            {
                string rest = raw[(spaceIdx + 1)..].TrimStart();
                commandArgs = rest.Length == 0 ? null : rest;
            }
        }

        async Task DispatchUserInputAsync(IServiceProvider services, ModuleContext ctx, string inputKey, Update update, Message message, CancellationToken cancellationToken)
        {
            ActionDescriptor? desc = _registry.FindUserInputHandler(inputKey);
            if (desc is null)
            {
                _logger.LogWarning("Bot {BotId}: OnUserInput handler '{Key}' not found", _botId, inputKey);
                return;
            }
            await InvokeAsync(desc, services, ctx, update, UpdateType.Message, message, callbackQuery: null, routeValues: null, commandArgs: null, cancellationToken);
        }

        async Task DispatchRegexAsync(IServiceProvider services, ModuleContext ctx, string text, Update update, Message message, CancellationToken cancellationToken)
        {
            // _registry.AllRegexes is already sorted by RegexOrder ascending.
            foreach (ActionDescriptor desc in _registry.AllRegexes)
            {
                bool matched;
                try
                {
                    matched = desc.Regex!.IsMatch(text);
                }
                catch (RegexMatchTimeoutException ex)
                {
                    _logger.LogWarning(ex, "Bot {BotId}: regex '{Pattern}' timed out on {Module}.{Method}; treated as no match",
                        _botId, desc.Regex!.ToString(), desc.ModuleType.Name, desc.Method.Name);
                    continue;
                }
                if (!matched) continue;
                await InvokeAsync(desc, services, ctx, update, UpdateType.Message, message, callbackQuery: null, routeValues: null, commandArgs: null, cancellationToken);
                if (desc.RegexStopOnMatch) break;
            }
        }

        async Task InvokeAsync(
            ActionDescriptor desc,
            IServiceProvider services,
            ModuleContext ctx,
            Update update,
            UpdateType updateType,
            Message? message,
            CallbackQuery? callbackQuery,
            IReadOnlyDictionary<string, string>? routeValues,
            string? commandArgs,
            CancellationToken cancellationToken)
        {
            ModuleContext actionCtx = ctx with
            {
                Logger = (ILogger)services.GetRequiredService(typeof(ILogger<>).MakeGenericType(desc.ModuleType))
            };
            var updCtx = new UpdateContext
            {
                Module = actionCtx,
                Update = update,
                UpdateType = updateType,
                Message = message,
                CallbackQuery = callbackQuery,
                RouteValues = routeValues,
                CommandArgs = commandArgs,
                CancellationToken = cancellationToken,
            };
            await ModuleActionInvoker.InvokeAsync(desc, services, updCtx);
        }

        /// <summary>
        /// Set <see cref="CultureInfo.CurrentUICulture"/> from the resolved <see cref="ICultureProvider"/>
        /// so user services like <c>IStringLocalizer&lt;T&gt;</c> and <see cref="System.Resources.ResourceManager"/>
        /// pick the right culture for this update without manual setup. The default provider reads
        /// <see cref="ILanguageStateAccessor"/> which is registered when the user wires
        /// <c>opts.MapLanguage(...)</c>. No-op when no provider is registered or it returns null.
        ///
        /// No manual restore is needed: <see cref="CultureInfo.CurrentUICulture"/> on .NET Core 2.0+
        /// flows through <see cref="System.Threading.ExecutionContext"/>, so mutations inside this
        /// async method are scoped to its async-flow and the awaiting caller (the polling loop or
        /// webhook entry) keeps its own culture.
        /// </summary>
        static void ApplyCulture(IServiceProvider scopedProvider)
        {
            ICultureProvider? provider = scopedProvider.GetService<ICultureProvider>();
            if (provider?.GetCulture() is { } culture)
                CultureInfo.CurrentUICulture = culture;
        }

        /// <summary>
        /// Run any registered <see cref="IChatStateBootstrapper"/> for this scope so async-loaded
        /// chat states are in the cache by the time <see cref="ApplyCulture"/> and the handler
        /// constructor resolve them synchronously. No-op when no async chat-state was registered.
        /// </summary>
        static async ValueTask BootstrapChatStatesAsync(IServiceProvider scopedProvider, CancellationToken cancellationToken)
        {
            foreach (IChatStateBootstrapper bootstrapper in scopedProvider.GetServices<IChatStateBootstrapper>())
                await bootstrapper.EnsureLoadedAsync(cancellationToken);
        }

        void PopulateUpdateContext(IServiceScope scope, long chatId, long telegramUserId)
        {
            UpdateContextHolder holder = scope.ServiceProvider.GetRequiredService<UpdateContextHolder>();
            holder.BotId = _botId;
            holder.ChatId = chatId;
            holder.TelegramUserId = telegramUserId;
            holder.BotToken = _botToken;
            holder.Bot = _bot;
        }

        ModuleContext CreateContext(IServiceProvider services, long chatId, long telegramUserId, Type loggerType)
        {
            ILogger logger = (ILogger)services.GetRequiredService(typeof(ILogger<>).MakeGenericType(loggerType));
            return new ModuleContext
            {
                ServiceProvider = services,
                Bot = _bot,
                BotToken = _botToken,
                BotId = _botId,
                ChatId = chatId,
                TelegramUserId = telegramUserId,
                Logger = logger,
            };
        }
    }
}
