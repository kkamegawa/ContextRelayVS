using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using ContextRelay.Core.Adapters;
using ContextRelay.Core.Auth;
using ContextRelay.Core.Auth.Msal;
using ContextRelay.Core.Cache;
using ContextRelay.Core.Chat;
using ContextRelay.Core.Embedded;
using ContextRelay.Core.FileContext;
using ContextRelay.Core.Handoff;
using ContextRelay.Core.Models;
using ContextRelay.Core.Router;
using ContextRelay.Core.Settings;
using ContextRelay.Core.SharedStore;
using ContextRelay.Core.Snippets;
using ContextRelay.Core.Utilities;
using ContextRelay.VSExtension.ToolWindows;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Threading;

namespace ContextRelay.VSExtension.Services;

internal sealed class ContextRelayHost : IDisposable
{
    private sealed class ChatGenerationStoppedException : OperationCanceledException
    {
    }

    private sealed class CallbackProgress : IProgress<string>
    {
        private readonly Action<string> callback;

        public CallbackProgress(Action<string> callback)
        {
            this.callback = callback;
        }

        public void Report(string value) => callback(value);
    }

    private readonly record struct CreatedFileTargetContext(string RootDirectory, bool ShouldAddToSolutionExplorer, bool FolderWasSelected);
    private readonly record struct HandoffDocumentWriteContext(HandoffGenerationResult GenerationResult, CreatedFileTargetContext TargetContext);
    private readonly record struct SendAttachmentSelection(
        IReadOnlyList<ResolvedAttachment> Attachments,
        IReadOnlyList<string> SubmittedPendingIds);
    private readonly record struct ActiveChatResponse(
        string Text,
        ChatRequestStateMachine.Request RequestState);

    private readonly IContextRelayPackageServices packageServices;
    private readonly ContextRelayOutputLogger logger;
    private readonly ReentrantSemaphore gate = ReentrantSemaphore.Create(1, joinableTaskContext: null, mode: ReentrantSemaphore.ReentrancyMode.NotRecognized);
    private readonly CancellationTokenSource disposeCancellation = new();
    private readonly object draftQuerySync = new();
    private readonly object pendingAttachmentsSync = new();
    private readonly object activeChatRequestSync = new();
    private readonly ChatRequestStateMachine chatRequestStateMachine = new();
    private readonly Lazy<IContextRelayAuthProvider> authProvider;
    private readonly FileSystemSharedSessionStore sharedStore;
    private readonly SharedStoreWatcher watcher;
    private readonly SharedSnippetRepository snippetRepository;
    private readonly GraphHttpClient graphClient;
    private readonly Dictionary<ContextSource, IContextSearchAdapter> adapters;
    private readonly ICopilotChatAdapter copilotChatAdapter;
    private readonly WorkIqAdapter workIqAdapter;
    private readonly HandoffDocumentGenerator handoffDocumentGenerator;
    private TtlLruCache<string, ContextItem[]> searchCache = new();
    private ContextRelayHostState state = new();
    private string? lastSearchSummary;
    // Kept alongside currentSearchResults so lastSearchSummary can be rebuilt in a new UI language; it is
    // otherwise redundant with the summary text itself.
    private SlashCommandParseResult? lastSearchRoute;
    private string? copilotConversationId;
    private string? copilotConversationAssistantItemId;
    private string? workIqContextId;
    private string draftQueryText = string.Empty;
    private readonly List<ResolvedAttachment> pendingAttachments = new();
    private CancellationTokenSource? activeChatRequestCancellation;
    // Guarded by activeChatRequestSync, so StopGeneration cancels an in-flight /embedded request too.
    private CancellationTokenSource? activeEmbeddedRequestCancellation;
    // Counts Stop clicks, so one that arrives while a submission still waits for gate or settings,
    // before there is a request to cancel, is not lost.
    private int stopRequestCount;
    private readonly EmbeddedSearchService embeddedSearchService;
    private string? embeddedSettingsFingerprint;
    // The source used by the next /embedded request; Esc in the selector clears it.
    private string? selectedEmbeddedContainerTypeId;
    // The last source chosen in this session, used as the selector's initial highlight.
    private string? lastSelectedEmbeddedContainerTypeId;
    private string? cacheWorkspaceRoot;
    private int cacheTtlSeconds = 300;
    private int cacheMaxEntries = 200;
    private ContextItem[] currentSearchResults = Array.Empty<ContextItem>();
    private bool initialized;
    private bool isStreaming;
    private string streamingResponseText = string.Empty;
    private bool shouldResolveSignedInUser;
    private int deferredSignedInUserResolutionScheduled;

    public ContextRelayHost(IContextRelayPackageServices packageServices, ContextRelayOutputLogger logger)
    {
        this.packageServices = packageServices;
        this.logger = logger;
        authProvider = new Lazy<IContextRelayAuthProvider>(
            static () => new MsalAuthProvider(),
            LazyThreadSafetyMode.ExecutionAndPublication);

        var sharedStoreOptions = SharedStoreOptions.CreateDefault("vs", typeof(ContextRelayHost).Assembly.GetName().Version?.ToString() ?? "0.1.0");
        watcher = new SharedStoreWatcher(sharedStoreOptions.RootDirectory, sharedStoreOptions.WatcherDebounceMilliseconds);
        watcher.Changed += OnSharedStoreChanged;
        sharedStore = new FileSystemSharedSessionStore(sharedStoreOptions, watcher: watcher);
        snippetRepository = new SharedSnippetRepository(sharedStore, watcher, ownsWatcher: false);

        graphClient = new GraphHttpClient(new System.Net.Http.HttpClient(), logger);
        adapters = new Dictionary<ContextSource, IContextSearchAdapter>
        {
            [ContextSource.Mail] = new MailSearchAdapter(graphClient),
            [ContextSource.Teams] = new TeamsSearchAdapter(graphClient),
            [ContextSource.SharePoint] = new RetrievalSearchAdapter(RetrievalDataSource.SharePoint, graphClient),
            [ContextSource.OneDrive] = new RetrievalSearchAdapter(RetrievalDataSource.OneDriveBusiness, graphClient),
            [ContextSource.Connectors] = new RetrievalSearchAdapter(RetrievalDataSource.ExternalItem, graphClient),
            [ContextSource.OneNote] = new OneNoteSearchAdapter(graphClient),
            [ContextSource.Planner] = new PlannerSearchAdapter(graphClient),
            [ContextSource.Todo] = new TodoSearchAdapter(graphClient)
        };
        embeddedSearchService = new EmbeddedSearchService(new EmbeddedRetrievalAdapter(new RetrievalClient(graphClient)));
        copilotChatAdapter = new CopilotChatAdapter(graphClient);
        workIqAdapter = new WorkIqAdapter(new System.Net.Http.HttpClient(), logger, ownsHttpClient: true);
        handoffDocumentGenerator = new HandoffDocumentGenerator(sharedStore);
        settingsReloadCoalescer = new ReloadCoalescer(
            ReloadSettingsLanguageAsync,
            ex => logger.LogError("Unable to apply a UI language change from the shared settings file.", ex));
    }

    private FileSystemWatcher? settingsWatcher;
    private readonly ReloadCoalescer settingsReloadCoalescer;

    public event EventHandler<ContextRelayStateChangedEventArgs>? StateChanged;

    public void UpdateDraftQueryText(string queryText)
    {
        lock (draftQuerySync)
        {
            draftQueryText = queryText ?? string.Empty;
        }
    }

    public void LogUiDiagnostic(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        logger.LogDiagnostic($"[ui] {message}");
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await gate.ExecuteAsync(async () =>
        {
            if (initialized)
            {
                return;
            }

            await logger.InitializeAsync(cancellationToken).ConfigureAwait(false);
            initialized = true;
            await RefreshStateCoreAsync(ContextRelayLocalizedStrings.ReadyStatus, GetDraftQueryText(), cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task ReportToolWindowInitializationFailureAsync(Exception exception, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(exception);

        logger.LogError("ContextRelay tool window initialization failed.", exception);

        await gate.ExecuteAsync(() =>
        {
            state = new ContextRelayHostState
            {
                QueryText = GetDraftQueryText(),
                HelpText = ContextRelayLocalizedStrings.GenericHelpText,
                StatusMessage = ContextRelayLocalizedStrings.GetToolWindowInitializationFailedStatus(exception.Message),
                IsStatusError = true,
                SignedInUser = state.SignedInUser,
                LastHandoffPath = state.LastHandoffPath,
                SearchResults = state.SearchResults,
                Snippets = state.Snippets,
                ChatHistory = state.ChatHistory
            };
            return Task.CompletedTask;
        }, cancellationToken).ConfigureAwait(false);

        StateChanged?.Invoke(this, new ContextRelayStateChangedEventArgs(state));
    }

    public async Task<ContextRelayHostState> GetStateAsync()
    {
        var settings = await packageServices.GetSettingsSnapshotAsync().ConfigureAwait(false);
        logger.SetDebugLoggingEnabled(settings.EnableGraphDebugLogging, settings.EnableWorkIqDebugLogging);

        await gate.ExecuteAsync(async () =>
        {
            // ContextRelayLocalizedStrings is process-wide static state, and GetSettingsSnapshotAsync
            // above already applied it as a side effect before this call reached gate — a concurrent
            // caller could have changed it again in between. Re-apply it here, now that gate is held, so
            // it cannot change again before the status/summary rebuild below reads it.
            ContextRelayLocalizedStrings.SetUiLanguage(settings.UiLanguage);

            // Reproduce the current status in the (possibly changed) UI language when it is one of the
            // fixed status resources; a message built from a captured argument (a count, a path, an
            // exception detail) is left as-is rather than risk showing a wrong or malformed value.
            ContextRelayLocalizedStrings.TryRelocalizeStaticStatus(state.StatusMessage, out var statusMessage);

            // Preserve the deferred first account lookup; refresh an already initialized auth session.
            shouldResolveSignedInUser |= authProvider.IsValueCreated;
            await RefreshStateCoreAsync(statusMessage, GetDraftQueryText(), CancellationToken.None, state.IsStatusError).ConfigureAwait(false);
        }, CancellationToken.None).ConfigureAwait(false);

        return state;
    }

    public async Task<ContextRelayHostState> UpdateUiLanguageAsync(string uiLanguage, CancellationToken cancellationToken = default)
    {
        await packageServices.UpdateUiLanguageAsync(uiLanguage, cancellationToken).ConfigureAwait(false);

        await gate.ExecuteAsync(async () =>
        {
            // Mirrors GetStateAsync: re-apply under gate so a concurrent caller cannot change the
            // language again before this explicit choice's own rebuild below reads it.
            ContextRelayLocalizedStrings.SetUiLanguage(ContextRelaySettingsStore.NormalizeUiLanguage(uiLanguage));
            await RefreshStateCoreAsync(ContextRelayLocalizedStrings.ReadyStatus, GetDraftQueryText(), cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

        return state;
    }

    /// <summary>
    /// Watches the shared settings file so a language change saved from the Options page reaches an
    /// already-open tool window; the Options page runs in another process and cannot call the host.
    /// </summary>
    public void StartSettingsLanguageWatcher()
    {
        if (settingsWatcher is not null || disposeCancellation.IsCancellationRequested)
        {
            return;
        }

        FileSystemWatcher? created = null;
        try
        {
            var directory = Path.GetDirectoryName(ContextRelaySettingsStore.SettingsFilePath);
            if (string.IsNullOrEmpty(directory))
            {
                return;
            }

            // A fresh profile has no settings directory yet; create it so the first save raises Created.
            Directory.CreateDirectory(directory);

            created = new FileSystemWatcher(directory, Path.GetFileName(ContextRelaySettingsStore.SettingsFilePath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            };
            FileSystemEventHandler handler = (_, _) => _ = OnSettingsFileChangedAsync();
            created.Changed += handler;
            created.Created += handler;
            created.Renamed += (_, _) => _ = OnSettingsFileChangedAsync();
            created.EnableRaisingEvents = true;
            settingsWatcher = created;
        }
        catch (Exception ex)
        {
            // Live Options refresh is auxiliary; the panel must keep working without it.
            created?.Dispose();
            logger.LogError("Unable to watch the shared settings file; Options language changes apply when the tool window is reopened.", ex);
        }
    }

    private async Task OnSettingsFileChangedAsync()
    {
        try
        {
            // Saves arrive as several file events; wait so only one reload runs per save.
            await Task.Delay(300, disposeCancellation.Token).ConfigureAwait(false);

            // settingsReloadCoalescer guarantees a save that arrives while a reload is already running is
            // not lost, and that a failed reload retries with backoff instead of abandoning it. The dispose
            // token stops that retry loop (rather than letting it run forever) once the host is disposed.
            await settingsReloadCoalescer.TriggerAsync(disposeCancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.LogError("Unable to apply a UI language change from the shared settings file.", ex);
        }
    }

    private async Task ReloadSettingsLanguageAsync()
    {
        if (!ContextRelaySettingsStore.TryLoadSettings(out var settings))
        {
            // A transient read failure (for example the file is caught mid-write by a concurrent save)
            // must never be mistaken for "no change": LoadSettings() would silently substitute a default
            // snapshot here, which can spuriously equal the current language and hide a real save. Throw
            // so settingsReloadCoalescer re-arms this trigger and retries with backoff instead.
            throw new IOException("Unable to read the shared settings file while applying a UI language change.");
        }

        if (ObserveEmbeddedSettings(settings))
        {
            // Bumped outside gate so an in-flight /embedded request (which holds gate) sees it and is discarded.
            await RemoveEmbeddedResultsAsync(ContextRelayLocalizedStrings.EmbeddedResultsDiscardedStatus).ConfigureAwait(false);
        }

        if (!string.Equals(
                ContextRelaySettingsStore.NormalizeUiLanguage(settings.UiLanguage),
                ContextRelayLocalizedStrings.CurrentUiLanguage,
                StringComparison.Ordinal))
        {
            // GetStateAsync reloads the full language state (including the host locale for auto)
            // and raises StateChanged so the open view model refreshes its labels.
            await GetStateAsync().ConfigureAwait(false);
        }
    }

    public void StartDeferredSignedInUserResolution()
    {
        if (Interlocked.Exchange(ref deferredSignedInUserResolutionScheduled, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), disposeCancellation.Token).ConfigureAwait(false);

                // Guard against the host being disposed right after the delay completes.
                if (disposeCancellation.IsCancellationRequested)
                {
                    return;
                }

                shouldResolveSignedInUser = true;
                await RefreshStateAsync(state.StatusMessage, state.IsStatusError).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                logger.LogWarning($"Deferred signed-in-user refresh failed: {ex.Message}");
            }
        }, disposeCancellation.Token);
    }

    /// <summary>Captures the current Stop generation before the view model exposes its Stop action.</summary>
    public int CaptureStopRequestEpoch() => Volatile.Read(ref stopRequestCount);

    public Task<ContextRelayHostState> SubmitQueryAsync(
        string input,
        IClientContext? clientContext = null,
        CancellationToken cancellationToken = default)
    {
        return SubmitQueryAtStopEpochAsync(input, clientContext, CaptureStopRequestEpoch(), cancellationToken);
    }

    /// <summary>Submits a query using the Stop generation captured before the Stop action became visible.</summary>
    public async Task<ContextRelayHostState> SubmitQueryAtStopEpochAsync(
        string input,
        IClientContext? clientContext,
        int stopRequestsAtSubmission,
        CancellationToken cancellationToken = default)
    {
        RouteTarget? submittedRoute = null;
        return await gate.ExecuteAsync<ContextRelayHostState>(async () =>
        {
            try
            {
                var trimmed = input?.Trim() ?? string.Empty;
                var route = SlashCommandRouter.Parse(trimmed);
                submittedRoute = route.Target;
                state.QueryText = trimmed;
                UpdateDraftQueryText(trimmed);

                if (route.Target == RouteTarget.Clear)
                {
                    chatRequestStateMachine.Clear();
                    await sharedStore.ClearAsync(SharedStoreFileKind.ChatHistory, cancellationToken).ConfigureAwait(false);
                    await snippetRepository.ClearAsync(cancellationToken).ConfigureAwait(false);
                    currentSearchResults = Array.Empty<ContextItem>();
                    lastSearchRoute = null;
                    lastSearchSummary = null;
                    copilotConversationId = null;
                    copilotConversationAssistantItemId = null;
                    workIqContextId = null;
                    return await RefreshStateCoreAsync(ContextRelayLocalizedStrings.ChatAndSnippetsClearedStatus, trimmed, cancellationToken).ConfigureAwait(false);
                }

                // /embedded has its own pre-validation (activation, source, query length) before IsEmpty,
                // and its own dedicated token instead of the shared one below.
                if (route.Target == RouteTarget.SharePointEmbedded)
                {
                    return await HandleEmbeddedCommandAsync(trimmed, route, stopRequestsAtSubmission, cancellationToken).ConfigureAwait(false);
                }

                if (route.IsEmpty)
                {
                    return await RefreshStateCoreAsync(ContextRelayLocalizedStrings.TypeQueryStatus, trimmed, cancellationToken).ConfigureAwait(false);
                }

                var settings = await packageServices.GetSettingsSnapshotAsync(cancellationToken).ConfigureAwait(false);
                logger.SetDebugLoggingEnabled(settings.EnableGraphDebugLogging, settings.EnableWorkIqDebugLogging);
                graphClient.BaseUrl = settings.ToAuthSettings().GraphEndpoint;
                logger.LogDiagnostic(
                    $"SubmitQuery target={route.Target} command={(string.IsNullOrWhiteSpace(route.SlashCommandName) ? "(chat)" : route.SlashCommandName)} " +
                    $"inputLength={trimmed.Length} queryLength={route.Query.Length}");
                await EnsureCacheReadyAsync(settings, cancellationToken).ConfigureAwait(false);
                var enabledSources = GetEnabledSources(route, settings);
                if (enabledSources.Count == 0 &&
                    route.Target != RouteTarget.Ask &&
                    route.Target != RouteTarget.Chat &&
                    route.Target != RouteTarget.WorkIq)
                {
                    return await RefreshStateCoreAsync(ContextRelayLocalizedStrings.RequestedSourceDisabledStatus, trimmed, cancellationToken, isError: true).ConfigureAwait(false);
                }

                var authSettings = settings.ToAuthSettings();
                shouldResolveSignedInUser = true;
                var filePrompt = route.Target switch
                {
                    RouteTarget.Chat => await ResolveFilePromptAsync(trimmed, route.Query, trimmed, settings.ChatMaxAttachedFiles, cancellationToken).ConfigureAwait(false),
                    RouteTarget.Ask => await ResolveFilePromptAsync(route.Query, route.Query, trimmed, settings.ChatMaxAttachedFiles, cancellationToken).ConfigureAwait(false),
                    RouteTarget.WorkIq => await ResolveFilePromptAsync(route.Query, route.Query, trimmed, FileMentionResolver.MaxFileMentions, cancellationToken).ConfigureAwait(false),
                    _ => new FilePromptContext(route.Query, Array.Empty<ResolvedFileMention>())
                };
                if (filePrompt is null)
                {
                    return state;
                }

                if (route.Target == RouteTarget.WorkIq)
                {
                    return await HandleWorkIqCommandAsync(trimmed, filePrompt.Prompt, authSettings, settings, filePrompt.Files, cancellationToken).ConfigureAwait(false);
                }

                // Build and validate the /ask payload before authentication. A request without explicit
                // context must be rejected locally instead of triggering token acquisition or network work.
                if (route.Target == RouteTarget.Ask)
                {
                    if (!settings.EnableChatPreview)
                    {
                        return await RefreshStateCoreAsync(ContextRelayLocalizedStrings.AskDisabledStatus, trimmed, cancellationToken, isError: true).ConfigureAwait(false);
                    }

                    var (_, askContextPayload) = await BuildSendContextAsync(
                        filePrompt.Files,
                        settings,
                        clientContext,
                        cancellationToken).ConfigureAwait(false);
                    if (!askContextPayload.HasGroundingContext)
                    {
                        return await RefreshStateCoreAsync(ContextRelayLocalizedStrings.AskRequiresContextStatus, trimmed, cancellationToken, isError: true).ConfigureAwait(false);
                    }
                }

                var featureOptions = settings.ToFeatureOptions();
                ContextRelayAccessToken token;
                try
                {
                    token = await authProvider.Value.GetAccessTokenAsync(authSettings, featureOptions, cancellationToken).ConfigureAwait(false);
                }
                catch (ContextRelayAuthenticationException ex)
                {
                    logger.LogError("Authentication failed.", ex);
                    return await RefreshStateCoreAsync(ex.Message, trimmed, cancellationToken, isError: true).ConfigureAwait(false);
                }

                ObserveEmbeddedAccount(token.Account);

                if (route.Target == RouteTarget.Chat)
                {
                    if (!settings.EnableChatPreview)
                    {
                        return await RefreshStateCoreAsync(ContextRelayLocalizedStrings.ChatPreviewDisabledStatus, trimmed, cancellationToken, isError: true).ConfigureAwait(false);
                    }

                    return await HandleChatCommandAsync(
                        trimmed,
                        filePrompt.Prompt,
                        token.AccessToken,
                        filePrompt.Files,
                        settings,
                        clientContext,
                        cancellationToken).ConfigureAwait(false);
                }

                if (route.Target == RouteTarget.Ask)
                {
                    var conversationId = await EnsureCopilotConversationAsync(token.AccessToken, cancellationToken).ConfigureAwait(false);
                    copilotConversationAssistantItemId = null;
                    // The pre-auth payload only guards against context-less requests. Sign-in and conversation
                    // creation can take a while, so re-read attachments at the actual send boundary.
                    var (attachmentSelection, contextPayload) = await BuildSendContextAsync(
                        filePrompt.Files,
                        settings,
                        clientContext,
                        cancellationToken).ConfigureAwait(false);
                    if (!contextPayload.HasGroundingContext)
                    {
                        return await RefreshStateCoreAsync(ContextRelayLocalizedStrings.AskRequiresContextStatus, trimmed, cancellationToken, isError: true).ConfigureAwait(false);
                    }

                    var requestMessage = AppendGroundingInstruction(filePrompt.Prompt, contextPayload);
                    LogChatPayloadDiagnostics("ask", requestMessage, contextPayload);
                    var includedPendingIds = GetIncludedPendingAttachmentIds(attachmentSelection, contextPayload);
                    var response = await SendCopilotMessageAsync(
                        token.AccessToken,
                        conversationId,
                        requestMessage,
                        contextPayload.SendOptions,
                        includedPendingIds,
                        cancellationToken).ConfigureAwait(false);
                    var reply = response.Text;
                    if (string.IsNullOrWhiteSpace(reply))
                    {
                        throw new InvalidOperationException("Microsoft 365 Copilot returned an empty response.");
                    }

                    var normalizedReply = NormalizeAssistantReplyForDisplay(RouteTarget.Ask, requestMessage, reply);
                    copilotConversationAssistantItemId = await AppendChatHistoryAsync(
                        filePrompt.Prompt,
                        normalizedReply,
                        "ask",
                        contextPayload.Labels,
                        cancellationToken,
                        response.RequestState).ConfigureAwait(false);
                    logger.LogInformation("Handled /ask with Microsoft 365 Copilot.");
                    var includedAttachmentCount = contextPayload.IncludedAttachmentIds.Count;
                    var askStatus = includedAttachmentCount == 0
                        ? ContextRelayLocalizedStrings.GetAskReplyShownStatus(contextPayload.IncludedPinnedSnippetCount)
                        : ContextRelayLocalizedStrings.GetAskReplyShownWithContextBreakdownStatus(contextPayload.IncludedPinnedSnippetCount, includedAttachmentCount);
                    return await RefreshStateCoreAsync(
                        AddCopilotIntegrityWarningIfNeeded(askStatus),
                        trimmed,
                        cancellationToken).ConfigureAwait(false);
                }

                var tasks = enabledSources
                    .Select(source => SearchSourceAsync(source, token.AccessToken, route.Query, settings.MaxResults, settings.CacheTtlSeconds, cancellationToken))
                    .ToArray();
                var results = (await Task.WhenAll(tasks).ConfigureAwait(false))
                    .SelectMany(items => items)
                    .OrderByDescending(item => ParseTimestamp(item.Timestamp))
                    .ThenBy(item => item.Source)
                    .Take(settings.MaxResults * Math.Max(1, enabledSources.Count))
                    .ToArray();

                currentSearchResults = results;
                lastSearchRoute = route;
                // RefreshStateCoreAsync rebuilds lastSearchSummary from lastSearchRoute/currentSearchResults
                // below, in the current UI language, under the same gate hold as this assignment.
                await AppendSearchHistoryAsync(trimmed, results, cancellationToken).ConfigureAwait(false);
                await PersistCacheIfNeededAsync(settings, cancellationToken).ConfigureAwait(false);
                logger.LogInformation($"Search completed with {results.Length} result(s).");
                return await RefreshStateCoreAsync(
                    results.Length == 0
                        ? ContextRelayLocalizedStrings.NoResultsFoundStatus
                        : ContextRelayLocalizedStrings.GetFoundResultsStatus(results.Length),
                    trimmed,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (ChatGenerationStoppedException)
            {
                logger.LogInformation("Microsoft 365 Copilot response generation was stopped by the user.");
                return await RefreshStateCoreAsync(
                    ContextRelayLocalizedStrings.ChatResponseCancelledStatus,
                    input?.Trim() ?? string.Empty,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || disposeCancellation.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError("Search execution failed.", ex);
                var statusMessage = submittedRoute is RouteTarget.Chat or RouteTarget.Ask
                    ? ContextRelayLocalizedStrings.GetChatResponseFailedStatus(ex.Message)
                    : ex.Message;
                return await RefreshStateCoreAsync(statusMessage, input?.Trim() ?? string.Empty, cancellationToken, isError: true).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ContextRelayHostState> PinSnippetAsync(ContextItem item, CancellationToken cancellationToken = default)
    {
        return await gate.ExecuteAsync<ContextRelayHostState>(async () =>
        {
            var existing = await snippetRepository.GetAllAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            var itemKey = ContextItemKeys.Build(item);
            var matchingSnippetIds = existing
                .Where(snippet => snippet.Metadata.ContainsKey("contextItemKey") &&
                    snippet.Metadata["contextItemKey"].GetString() == itemKey)
                .Select(snippet => snippet.Id)
                .ToArray();

            if (matchingSnippetIds.Length > 0)
            {
                foreach (var snippetId in matchingSnippetIds)
                {
                    await snippetRepository.DeleteAsync(snippetId, cancellationToken).ConfigureAwait(false);
                }

                logger.LogInformation($"Unpinned snippet '{item.Title}'.");
                return await RefreshStateCoreAsync(ContextRelayLocalizedStrings.ResultUnpinnedStatus, GetDraftQueryText(), cancellationToken).ConfigureAwait(false);
            }

            var hydrationResult = await TryHydrateContextItemForHandoffAsync(item, cancellationToken).ConfigureAwait(false);
            var metadata = new Dictionary<string, JsonElement>
            {
                ["contextItemKey"] = JsonSerializer.SerializeToElement(itemKey)
            };
            var snippetText = hydrationResult.Item.Snippet;
            if (hydrationResult.Item.Source == ContextSource.SharePointEmbedded)
            {
                // Keep every extract so Chat, /ask, and handoff get the same text as the preview.
                EmbeddedSnippetMetadata.AddPinMetadata(hydrationResult.Item, metadata);
                snippetText = EmbeddedSnippetMetadata.BuildContextText(hydrationResult.Item);
            }

            await snippetRepository.SaveAsync(new SaveSnippetRequest
            {
                Name = hydrationResult.Item.Title,
                Source = ContextSourceSchema.ToSnippetSource(hydrationResult.Item.Source),
                SourceUrl = hydrationResult.Item.Url,
                Snippet = snippetText,
                Metadata = metadata
            }, cancellationToken).ConfigureAwait(false);

            logger.LogInformation($"Pinned snippet '{item.Title}'.");
            return await RefreshStateCoreAsync(
                hydrationResult.FellBackToExcerpt
                    ? ContextRelayLocalizedStrings.ResultPinnedWithExcerptFallbackStatus
                    : ContextRelayLocalizedStrings.ResultPinnedStatus,
                GetDraftQueryText(),
                cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task CopyResultToClipboardAsync(ContextItem item, CancellationToken cancellationToken = default)
    {
        var text = FormatContextItemForClipboard(item);
        await CopyTextToClipboardAsync(text, ContextRelayLocalizedStrings.ResultCopiedStatus, cancellationToken).ConfigureAwait(false);
    }

    public async Task AppendResultToHandoffAsync(ContextItem item, CancellationToken cancellationToken = default)
    {
        await gate.ExecuteAsync(async () =>
        {
            var handoffContext = await TryEnsureHandoffDocPathAsync(cancellationToken).ConfigureAwait(false);
            if (handoffContext is null)
            {
                await RefreshStateCoreAsync(ContextRelayLocalizedStrings.CreatedFilesFolderSelectionCanceledStatus, GetDraftQueryText(), cancellationToken).ConfigureAwait(false);
                return;
            }

            var handoffPath = handoffContext.Value.GenerationResult.HandoffPath ?? handoffContext.Value.GenerationResult.PlanPath;
            var hydrated = await TryHydrateContextItemForHandoffAsync(item, cancellationToken).ConfigureAwait(false);
            var excerpt = BuildHandoffExcerpt(hydrated.Item);
            await AppendMarkdownToFileAsync(handoffPath, excerpt, cancellationToken).ConfigureAwait(false);
            await RefreshStateCoreAsync(ContextRelayLocalizedStrings.AppendedToHandoffStatus, GetDraftQueryText(), cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ContextRelayHostState> DeleteSnippetAsync(string id, CancellationToken cancellationToken = default)
    {
        return await gate.ExecuteAsync<ContextRelayHostState>(async () =>
        {
            await snippetRepository.DeleteAsync(id, cancellationToken).ConfigureAwait(false);
            return await RefreshStateCoreAsync(ContextRelayLocalizedStrings.SnippetRemovedStatus, GetDraftQueryText(), cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ContextRelayHostState> ClearSnippetsAsync(CancellationToken cancellationToken = default)
    {
        return await gate.ExecuteAsync<ContextRelayHostState>(async () =>
        {
            await snippetRepository.ClearAsync(cancellationToken).ConfigureAwait(false);
            return await RefreshStateCoreAsync(ContextRelayLocalizedStrings.SnippetsClearedStatus, GetDraftQueryText(), cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ContextRelayHostState> ClearChatAsync(CancellationToken cancellationToken = default)
    {
        chatRequestStateMachine.Clear();
        return await gate.ExecuteAsync<ContextRelayHostState>(async () =>
        {
            await sharedStore.ClearAsync(SharedStoreFileKind.ChatHistory, cancellationToken).ConfigureAwait(false);
            currentSearchResults = Array.Empty<ContextItem>();
            lastSearchRoute = null;
            lastSearchSummary = null;
            copilotConversationId = null;
            copilotConversationAssistantItemId = null;
            workIqContextId = null;
            return await RefreshStateCoreAsync(ContextRelayLocalizedStrings.ChatHistoryClearedStatus, GetDraftQueryText(), cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ContextRelayHostState> ClearCacheAsync(CancellationToken cancellationToken = default)
    {
        // Invalidate before waiting for gate: an in-flight /embedded request holds gate and must see the
        // new generation when its response arrives, so it is neither cached nor shown.
        embeddedSearchService.Invalidate();
        return await gate.ExecuteAsync<ContextRelayHostState>(async () =>
        {
            searchCache.Clear();
            StripEmbeddedResults();
            var settings = await packageServices.GetSettingsSnapshotAsync(cancellationToken).ConfigureAwait(false);
            logger.SetDebugLoggingEnabled(settings.EnableGraphDebugLogging, settings.EnableWorkIqDebugLogging);
            await PersistCacheIfNeededAsync(settings, cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Search cache cleared.");
            return await RefreshStateCoreAsync(ContextRelayLocalizedStrings.SearchCacheClearedStatus, GetDraftQueryText(), cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ContextRelayHostState> AddFilesToQueryAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await SyncDebugLoggingOptionsAsync(cancellationToken).ConfigureAwait(false);
            var currentQuery = GetDraftQueryText();
            logger.LogDiagnostic($"[ui] AddFilesToQuery invoked with currentQueryLength={currentQuery.Length}");
            var workspaceRoots = await packageServices.GetWorkspaceRootsAsync(cancellationToken).ConfigureAwait(false);
            PrunePendingAttachmentsFromCurrentWorkspace(workspaceRoots);
            var settings = await packageServices.GetSettingsSnapshotAsync(cancellationToken).ConfigureAwait(false);
            if (settings.ChatMaxAttachedFiles == 0)
            {
                await PublishAttachmentStateAsync(ContextRelayLocalizedStrings.GetFilePickerMentionLimitReachedStatus(0), isError: true).ConfigureAwait(false);
                return state;
            }

            var selectedFiles = await packageServices
                .PickWorkspaceFilesAsync(workspaceRoots.Count > 0 ? workspaceRoots[0] : null, cancellationToken)
                .ConfigureAwait(false);
            logger.LogDiagnostic($"[ui] AddFilesToQuery picker returned selectedFileCount={selectedFiles.Count}");
            if (selectedFiles.Count == 0)
            {
                logger.LogDiagnostic("[ui] AddFilesToQuery canceled because no files were selected.");
                await PublishAttachmentStateAsync(ContextRelayLocalizedStrings.FilePickerNoFilesSelectedStatus).ConfigureAwait(false);
                return state;
            }

            if (workspaceRoots.Count == 0)
            {
                workspaceRoots = await packageServices.GetWorkspaceRootsAsync(cancellationToken).ConfigureAwait(false);
            }

            var addedCount = 0;
            var skippedCount = 0;
            lock (pendingAttachmentsSync)
            {
                foreach (var path in selectedFiles)
                {
                    if (pendingAttachments.Count >= settings.ChatMaxAttachedFiles ||
                        !WorkspaceFileAttachmentResolver.TryResolve(path, workspaceRoots, out var attachment) ||
                        attachment is null ||
                        pendingAttachments.Any(item => string.Equals(item.AbsolutePath, attachment.AbsolutePath, StringComparison.OrdinalIgnoreCase)))
                    {
                        skippedCount++;
                        continue;
                    }

                    attachment.DisplayName = attachment.RelativePath.Replace(Path.DirectorySeparatorChar, '/');
                    pendingAttachments.Add(attachment);
                    chatRequestStateMachine.AddPendingAttachment(attachment.Id);
                    addedCount++;
                }
            }

            var status = skippedCount > 0
                ? ContextRelayLocalizedStrings.GetFilePickerFilesAddedPartialStatus(addedCount, skippedCount)
                : ContextRelayLocalizedStrings.GetFilePickerFilesAddedStatus(addedCount);
            await PublishAttachmentStateAsync(status, isError: skippedCount > 0).ConfigureAwait(false);
            return state;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError("Adding local files to the query failed.", ex);
            await PublishAttachmentStateAsync(ContextRelayLocalizedStrings.FilePickerAddFilesFailedStatus, isError: true).ConfigureAwait(false);
            return state;
        }
    }

    public async Task<ContextRelayHostState> GenerateHandoffAsync(CancellationToken cancellationToken = default)
    {
        return await gate.ExecuteAsync<ContextRelayHostState>(async () =>
        {
            var handoffContext = await TryEnsureHandoffDocsAsync(cancellationToken).ConfigureAwait(false);
            if (handoffContext is null)
            {
                return await RefreshStateCoreAsync(ContextRelayLocalizedStrings.CreatedFilesFolderSelectionCanceledStatus, GetDraftQueryText(), cancellationToken).ConfigureAwait(false);
            }

            var result = handoffContext.Value.GenerationResult;
            logger.LogInformation($"Generated handoff docs in '{result.OutputDirectory}'.");
            return await RefreshStateCoreAsync(ContextRelayLocalizedStrings.GetHandoffUpdatedStatus(result.WrittenFiles.Count), GetDraftQueryText(), cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task CopyHandoffPromptAsync(CancellationToken cancellationToken = default)
    {
        var handoffContext = await TryEnsureHandoffDocPathAsync(cancellationToken).ConfigureAwait(false);
        if (handoffContext is null)
        {
            await RefreshStateAsync(ContextRelayLocalizedStrings.CreatedFilesFolderSelectionCanceledStatus).ConfigureAwait(false);
            return;
        }

        var handoffPath = handoffContext.Value.GenerationResult.HandoffPath ?? handoffContext.Value.GenerationResult.PlanPath;
        var prompt = BuildHandoffPrompt(handoffPath);
        await packageServices.CopyTextToClipboardAsync(prompt, cancellationToken).ConfigureAwait(false);
        logger.LogInformation("Handoff prompt copied to clipboard.");
        await RefreshStateAsync(ContextRelayLocalizedStrings.HandoffPromptCopiedStatus).ConfigureAwait(false);
    }

    public async Task CopyAssistantTextAsync(string text, CancellationToken cancellationToken = default)
    {
        await CopyTextToClipboardAsync(text, ContextRelayLocalizedStrings.AssistantResponseCopiedStatus, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Copies the text of an expanded preview (all extracts of a result or pin).</summary>
    public async Task CopyPreviewTextAsync(string text, CancellationToken cancellationToken = default)
    {
        await CopyTextToClipboardAsync(text, ContextRelayLocalizedStrings.ResultCopiedStatus, cancellationToken).ConfigureAwait(false);
    }

    public async Task AppendAssistantTextToEditorAsync(string text, CancellationToken cancellationToken = default)
    {
        var applied = await packageServices.AppendToActiveDocumentAsync(text, cancellationToken).ConfigureAwait(false);
        await RefreshStateAsync(applied
            ? ContextRelayLocalizedStrings.AssistantResponseAppendedStatus
            : ContextRelayLocalizedStrings.NoActiveEditorStatus, isError: !applied).ConfigureAwait(false);
    }

    public async Task ReplaceEditorWithAssistantTextAsync(string text, CancellationToken cancellationToken = default)
    {
        var applied = await packageServices.ReplaceActiveDocumentAsync(text, cancellationToken).ConfigureAwait(false);
        await RefreshStateAsync(applied
            ? ContextRelayLocalizedStrings.AssistantResponseReplacedStatus
            : ContextRelayLocalizedStrings.NoActiveEditorStatus, isError: !applied).ConfigureAwait(false);
    }

    public async Task ContinueAssistantResponseAsync(string itemId, string existingText, CancellationToken cancellationToken = default)
    {
        await gate.ExecuteAsync(async () =>
        {
            try
            {
                if (string.IsNullOrWhiteSpace(copilotConversationId))
                {
                    await RefreshStateCoreAsync(ContextRelayLocalizedStrings.AssistantContinuationUnavailableStatus, GetDraftQueryText(), cancellationToken, isError: true).ConfigureAwait(false);
                    return;
                }

                var settings = await packageServices.GetSettingsSnapshotAsync(cancellationToken).ConfigureAwait(false);
                logger.SetDebugLoggingEnabled(settings.EnableGraphDebugLogging, settings.EnableWorkIqDebugLogging);
                graphClient.BaseUrl = settings.ToAuthSettings().GraphEndpoint;

                var authSettings = settings.ToAuthSettings();
                var token = await authProvider.Value
                    .GetAccessTokenAsync(authSettings, settings.ToFeatureOptions(), cancellationToken)
                    .ConfigureAwait(false);

                var history = await sharedStore.GetChatHistoryAsync(cancellationToken).ConfigureAwait(false);
                var currentItem = history.FirstOrDefault(item => string.Equals(item.Id, itemId, StringComparison.Ordinal));
                if (currentItem is null ||
                    !currentItem.IsCopilotAssistant ||
                    !string.Equals(copilotConversationAssistantItemId, currentItem.Id, StringComparison.Ordinal))
                {
                    await RefreshStateCoreAsync(ContextRelayLocalizedStrings.AssistantContinuationUnavailableStatus, GetDraftQueryText(), cancellationToken, isError: true).ConfigureAwait(false);
                    return;
                }

                // Clear the target before sending so a failed upsert cannot leave the
                // button active against an already-advanced server conversation.
                copilotConversationAssistantItemId = null;

                var continuationResponse = await ContinueCopilotMessageAsync(
                    token.AccessToken,
                    copilotConversationId!,
                    settings.ChatStreamResponses,
                    cancellationToken).ConfigureAwait(false);
                var continuation = continuationResponse.Text;
                if (string.IsNullOrWhiteSpace(continuation))
                {
                    throw new InvalidOperationException(ContextRelayLocalizedStrings.AssistantContinuationEmptyStatus);
                }

                var baseText = string.IsNullOrWhiteSpace(currentItem.Text) ? existingText : currentItem.Text;
                var stitched = CopilotChatAdapter.StitchAssistantResponses(baseText, continuation);
                if (string.Equals(stitched, baseText, StringComparison.Ordinal))
                {
                    await RefreshStateCoreAsync(ContextRelayLocalizedStrings.AssistantContinuationNoNewContentStatus, GetDraftQueryText(), cancellationToken).ConfigureAwait(false);
                    return;
                }

                RecordManualContinuationDiagnostics(stitched, copilotChatAdapter.LastResponseDiagnostics);
                var continuationItem = new SharedChatHistoryItem
                {
                    Id = currentItem.Id,
                    Role = currentItem.Role,
                    Text = stitched,
                    Timestamp = currentItem.Timestamp,
                    Metadata = new Dictionary<string, JsonElement>(currentItem.Metadata),
                    ExtensionData = new Dictionary<string, JsonElement>(currentItem.ExtensionData)
                };
                if (!continuationResponse.RequestState.TryRecordHistory())
                {
                    return;
                }
                await sharedStore.AppendChatHistoryAsync(new[] { continuationItem }, cancellationToken).ConfigureAwait(false);
                copilotConversationAssistantItemId = continuationItem.Id;
                logger.LogInformation("Fetched and updated Microsoft 365 Copilot continuation.");
                await RefreshStateCoreAsync(
                    AddCopilotIntegrityWarningIfNeeded(ContextRelayLocalizedStrings.AssistantResponseContinuedStatus),
                    GetDraftQueryText(),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (ChatGenerationStoppedException)
            {
                logger.LogInformation("Microsoft 365 Copilot continuation was stopped by the user.");
                await RefreshStateCoreAsync(
                    ContextRelayLocalizedStrings.ChatResponseCancelledStatus,
                    GetDraftQueryText(),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (ContextRelayAuthenticationException ex)
            {
                logger.LogError("Authentication failed while fetching Copilot continuation.", ex);
                await RefreshStateCoreAsync(ex.Message, GetDraftQueryText(), cancellationToken, isError: true).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError("Failed to fetch Copilot continuation.", ex);
                await RefreshStateCoreAsync(
                    ContextRelayLocalizedStrings.GetChatResponseFailedStatus(ex.Message),
                    GetDraftQueryText(),
                    cancellationToken, isError: true).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task OpenHandoffDocumentAsync(CancellationToken cancellationToken = default)
    {
        var handoffContext = await TryEnsureHandoffDocPathAsync(cancellationToken).ConfigureAwait(false);
        if (handoffContext is null)
        {
            await RefreshStateAsync(ContextRelayLocalizedStrings.CreatedFilesFolderSelectionCanceledStatus).ConfigureAwait(false);
            return;
        }

        var handoffPath = handoffContext.Value.GenerationResult.HandoffPath ?? handoffContext.Value.GenerationResult.PlanPath;
        await packageServices.OpenDocumentAsync(handoffPath, cancellationToken).ConfigureAwait(false);
        await RefreshStateAsync(ContextRelayLocalizedStrings.OpenedHandoffStatus).ConfigureAwait(false);
    }

    public async Task OpenCopilotChatWithPromptAsync(CancellationToken cancellationToken = default)
    {
        await CopyHandoffPromptAsync(cancellationToken).ConfigureAwait(false);
        var opened = await packageServices.TryOpenCopilotChatAsync(cancellationToken).ConfigureAwait(false);
        logger.LogInformation("Soft handoff prepared for Copilot. Prompt copied to clipboard.");
        await RefreshStateAsync(
            opened
                ? ContextRelayLocalizedStrings.OpenCopilotPromptAndPaneReadyStatus
                : ContextRelayLocalizedStrings.OpenCopilotPromptReadyStatus).ConfigureAwait(false);
    }

    public void ShowDebugLog()
    {
        _ = ShowDebugLogAsync();
    }

    public async Task ShowDebugLogAsync(CancellationToken cancellationToken = default)
    {
        await SyncDebugLoggingOptionsAsync(cancellationToken).ConfigureAwait(false);
        logger.ShowDebugPane();
        logger.LogDiagnostic("[ui] Debug log pane opened.");
        await RefreshStateAsync(ContextRelayLocalizedStrings.DebugLogOpenedStatus).ConfigureAwait(false);
    }

    public void OpenExternalUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        if (!ExternalUrlSafety.TryNormalizeExternalUrl(url, out var safeUrl))
        {
            logger.LogWarning("Blocked unsafe external URL open attempt.");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = safeUrl,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            logger.LogError($"Failed to open external URL '{safeUrl}'.", ex);
        }
    }

    public void Dispose()
    {
        disposeCancellation.Cancel();
        chatRequestStateMachine.Dispose();
        watcher.Changed -= OnSharedStoreChanged;
        workIqAdapter.Dispose();
        snippetRepository.Dispose();
        watcher.Dispose();
        settingsWatcher?.Dispose();
        gate.Dispose();
        disposeCancellation.Dispose();
    }

    private async Task<IReadOnlyList<ContextItem>> SearchSourceAsync(
        ContextSource source,
        string accessToken,
        string query,
        int maxResults,
        int ttlSeconds,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"{source}|{maxResults}|{query}";
        if (searchCache.TryGetValue(cacheKey, out var cached))
        {
            var storedAt = searchCache.GetStoredAt(cacheKey);
            return CloneItems(cached, true, storedAt, ttlSeconds);
        }

        var results = await adapters[source].SearchAsync(accessToken, query, maxResults, cancellationToken).ConfigureAwait(false);
        var stored = results.Select(CloneItem).ToArray();
        searchCache.Set(cacheKey, stored);
        return CloneItems(stored, false, searchCache.GetStoredAt(cacheKey), ttlSeconds);
    }

    private async Task EnsureCacheReadyAsync(ContextRelaySettingsSnapshot settings, CancellationToken cancellationToken)
    {
        var workspaceRoot = settings.PersistWorkspaceState ? await packageServices.GetSolutionRootAsync(cancellationToken).ConfigureAwait(false) : null;
        if (searchCache.Count > 0 &&
            workspaceRoot == cacheWorkspaceRoot &&
            cacheTtlSeconds == settings.CacheTtlSeconds &&
            cacheMaxEntries == settings.CacheMaxEntries)
        {
            return;
        }

        cacheTtlSeconds = settings.CacheTtlSeconds;
        cacheMaxEntries = settings.CacheMaxEntries;
        cacheWorkspaceRoot = workspaceRoot;
        searchCache = new TtlLruCache<string, ContextItem[]>(
            new TtlLruCacheOptions
            {
                TimeToLive = TimeSpan.FromSeconds(Math.Max(0, settings.CacheTtlSeconds)),
                MaxEntries = Math.Max(1, settings.CacheMaxEntries)
            },
            snapshot: await LoadCacheSnapshotAsync(workspaceRoot, settings, cancellationToken).ConfigureAwait(false));
    }

    private async Task<IReadOnlyList<TtlLruCacheSnapshotEntry<string, ContextItem[]>>> LoadCacheSnapshotAsync(
        string? workspaceRoot,
        ContextRelaySettingsSnapshot settings,
        CancellationToken cancellationToken)
    {
        if (!settings.PersistWorkspaceState || string.IsNullOrWhiteSpace(workspaceRoot))
        {
            return Array.Empty<TtlLruCacheSnapshotEntry<string, ContextItem[]>>();
        }

        var cachePath = GetCacheFilePath(workspaceRoot!);
        if (!File.Exists(cachePath))
        {
            return Array.Empty<TtlLruCacheSnapshotEntry<string, ContextItem[]>>();
        }

        try
        {
            using var stream = File.OpenRead(cachePath);
            var file = await JsonSerializer.DeserializeAsync<CacheSnapshotFile>(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            return file?.Entries ?? Array.Empty<TtlLruCacheSnapshotEntry<string, ContextItem[]>>();
        }
        catch (JsonException ex)
        {
            logger.LogWarning($"Ignoring corrupt cache snapshot '{cachePath}': {ex.Message}");
            return Array.Empty<TtlLruCacheSnapshotEntry<string, ContextItem[]>>();
        }
    }

    private async Task PersistCacheIfNeededAsync(ContextRelaySettingsSnapshot settings, CancellationToken cancellationToken)
    {
        if (!settings.PersistWorkspaceState || string.IsNullOrWhiteSpace(cacheWorkspaceRoot))
        {
            return;
        }

        var cachePath = GetCacheFilePath(cacheWorkspaceRoot!);
        Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
        using var stream = new FileStream(cachePath, FileMode.Create, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(
            stream,
            new CacheSnapshotFile { Entries = searchCache.ExportSnapshot().ToArray() },
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<HandoffDocumentWriteContext?> TryEnsureHandoffDocPathAsync(CancellationToken cancellationToken)
    {
        return await TryEnsureHandoffDocsAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<HandoffDocumentWriteContext?> TryEnsureHandoffDocsAsync(CancellationToken cancellationToken)
    {
        var settings = await packageServices.GetSettingsSnapshotAsync(cancellationToken).ConfigureAwait(false);
        logger.SetDebugLoggingEnabled(settings.EnableGraphDebugLogging, settings.EnableWorkIqDebugLogging);
        var targetContext = await TryResolveCreatedFileTargetContextAsync(cancellationToken).ConfigureAwait(false);
        if (targetContext is null)
        {
            logger.LogInformation("Skipped handoff generation because no target folder was selected.");
            return null;
        }

        var snippets = await snippetRepository.GetAllAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        var result = await handoffDocumentGenerator.GenerateAsync(
            new HandoffContext
            {
                Snippets = snippets,
                SearchSummary = lastSearchSummary
            },
            new HandoffGenerationOptions
            {
                OutputDirectory = string.IsNullOrWhiteSpace(settings.OutputDirectory) ? ".contextrelay" : settings.OutputDirectory,
                WorkspaceRoot = targetContext.Value.RootDirectory,
                FallbackRootDirectory = targetContext.Value.RootDirectory,
                IncludeHandoffDocument = true
            },
            cancellationToken).ConfigureAwait(false);
        await RegisterCreatedFilesAsync(result.WrittenFiles, targetContext.Value, cancellationToken).ConfigureAwait(false);
        return new HandoffDocumentWriteContext(result, targetContext.Value);
    }

    private async Task AppendSearchHistoryAsync(string query, IReadOnlyList<ContextItem> results, CancellationToken cancellationToken)
    {
        var response = results.Count == 0
            ? "No results found."
            : $"Found {results.Count} result(s): {string.Join(", ", results.Take(3).Select(item => item.Title))}";

        await sharedStore.AppendChatHistoryAsync(new[]
        {
            CreateChatItem("user", query),
            CreateChatItem("assistant", response)
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ContextRelayHostState> RemovePendingAttachmentAsync(string attachmentId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (pendingAttachmentsSync)
        {
            pendingAttachments.RemoveAll(item => string.Equals(item.Id, attachmentId, StringComparison.Ordinal));
        }
        chatRequestStateMachine.RemovePendingAttachment(attachmentId);

        await PublishAttachmentStateAsync(ContextRelayLocalizedStrings.ReadyStatus).ConfigureAwait(false);
        return state;
    }

    private Task PublishAttachmentStateAsync(string statusMessage, bool isError = false)
    {
        if (!chatRequestStateMachine.IsRunning)
        {
            return RefreshStateAsync(statusMessage, isError);
        }

        ResolvedAttachment[] snapshot;
        lock (pendingAttachmentsSync)
        {
            snapshot = pendingAttachments.Select(item => item.Clone()).ToArray();
        }

        state.StatusMessage = statusMessage;
        state.IsStatusError = isError;
        state.PendingAttachments = snapshot;
        StateChanged?.Invoke(this, new ContextRelayStateChangedEventArgs(state));
        return Task.CompletedTask;
    }

    private static ResolvedAttachment ToAttachment(ResolvedFileMention file) => new()
    {
        AbsolutePath = file.AbsolutePath,
        WorkspaceRoot = file.WorkspaceRoot,
        RelativePath = file.RelativePath,
        DisplayName = file.RelativePath
    };

    private async Task<SendAttachmentSelection> GetSendAttachmentsAsync(
        IReadOnlyList<ResolvedFileMention> mentions,
        ContextRelaySettingsSnapshot settings,
        IClientContext? clientContext,
        CancellationToken cancellationToken)
    {
        var maxAttachments = settings.ChatMaxAttachedFiles;
        if (maxAttachments <= 0)
        {
            return new SendAttachmentSelection(Array.Empty<ResolvedAttachment>(), Array.Empty<string>());
        }

        ResolvedAttachment? activeAttachment = null;
        IReadOnlyList<string> workspaceRoots = await packageServices.GetWorkspaceRootsAsync(cancellationToken).ConfigureAwait(false);
        var canonicalMentions = CanonicalizeMentions(mentions, workspaceRoots);
        ResolvedAttachment[] pendingSnapshot;
        PrunePendingAttachmentsFromCurrentWorkspace(workspaceRoots);
        lock (pendingAttachmentsSync)
        {
            pendingSnapshot = pendingAttachments.Select(item => item.Clone()).ToArray();
        }

        var canonicalPending = pendingSnapshot;
        if (settings.ChatAttachActiveEditor && clientContext is not null)
        {
            var snapshot = await packageServices.GetActiveEditorSnapshotAsync(clientContext, cancellationToken).ConfigureAwait(false);
            if (snapshot is not null)
            {
                if (WorkspaceFileAttachmentResolver.TryResolve(snapshot.FilePath, workspaceRoots, out activeAttachment) &&
                    activeAttachment is not null)
                {
                    activeAttachment.SelectionStartLine = snapshot.SelectionStartLine;
                    activeAttachment.SelectionEndLine = snapshot.SelectionEndLine;
                }
            }
        }

        return SelectSendAttachments(canonicalMentions, canonicalPending, activeAttachment, maxAttachments);
    }

    private static IReadOnlyList<ResolvedAttachment> CanonicalizePendingAttachments(
        IReadOnlyList<ResolvedAttachment> pending,
        IReadOnlyList<string> workspaceRoots)
    {
        var canonicalPending = new List<ResolvedAttachment>(pending.Count);
        foreach (var attachment in pending)
        {
            if (!WorkspaceFileAttachmentResolver.TryResolve(attachment.AbsolutePath, workspaceRoots, out var resolved) ||
                resolved is null)
            {
                continue;
            }

            resolved.Id = attachment.Id;
            resolved.DisplayName = attachment.DisplayName;
            resolved.SelectionStartLine = attachment.SelectionStartLine;
            resolved.SelectionEndLine = attachment.SelectionEndLine;
            canonicalPending.Add(resolved);
        }

        return canonicalPending;
    }

    private void PrunePendingAttachmentsFromCurrentWorkspace(IReadOnlyList<string> workspaceRoots)
    {
        IReadOnlyList<string> prunedPendingIds;
        lock (pendingAttachmentsSync)
        {
            prunedPendingIds = PrunePendingAttachments(pendingAttachments, workspaceRoots);
        }

        foreach (var attachmentId in prunedPendingIds)
        {
            chatRequestStateMachine.RemovePendingAttachment(attachmentId);
        }
    }

    private static IReadOnlyList<string> PrunePendingAttachments(
        List<ResolvedAttachment> pending,
        IReadOnlyList<string> workspaceRoots)
    {
        var canonicalPending = CanonicalizePendingAttachments(pending, workspaceRoots);
        var retainedIds = new HashSet<string>(canonicalPending.Select(item => item.Id), StringComparer.Ordinal);
        var prunedIds = pending
            .Where(item => !retainedIds.Contains(item.Id))
            .Select(item => item.Id)
            .ToArray();

        pending.Clear();
        pending.AddRange(canonicalPending);
        return prunedIds;
    }

    private static IReadOnlyList<ResolvedFileMention> CanonicalizeMentions(
        IReadOnlyList<ResolvedFileMention> mentions,
        IReadOnlyList<string> workspaceRoots)
    {
        var canonicalMentions = new List<ResolvedFileMention>(mentions.Count);
        foreach (var mention in mentions)
        {
            if (!WorkspaceFileAttachmentResolver.TryResolve(mention.AbsolutePath, workspaceRoots, out var resolved) ||
                resolved is null)
            {
                continue;
            }

            canonicalMentions.Add(new ResolvedFileMention
            {
                AbsolutePath = resolved.AbsolutePath,
                WorkspaceRoot = resolved.WorkspaceRoot,
                RelativePath = resolved.RelativePath,
                Uri = FilePathUri.FromPath(resolved.AbsolutePath)
            });
        }

        return canonicalMentions;
    }

    private static SendAttachmentSelection SelectSendAttachments(
        IReadOnlyList<ResolvedFileMention> mentions,
        IReadOnlyList<ResolvedAttachment> pending,
        ResolvedAttachment? activeAttachment,
        int maxAttachments)
    {
        if (maxAttachments <= 0)
        {
            return new SendAttachmentSelection(Array.Empty<ResolvedAttachment>(), Array.Empty<string>());
        }

        var result = new List<ResolvedAttachment>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mention in mentions)
        {
            if (result.Count >= maxAttachments)
            {
                break;
            }

            var attachment = ToAttachment(mention);
            var matchingPending = pending.FirstOrDefault(item =>
                string.Equals(item.AbsolutePath, attachment.AbsolutePath, StringComparison.OrdinalIgnoreCase));
            if (matchingPending is not null)
            {
                attachment.Id = matchingPending.Id;
            }

            if (seen.Add(attachment.AbsolutePath))
            {
                result.Add(attachment);
            }
        }

        foreach (var attachment in pending)
        {
            if (result.Count >= maxAttachments)
            {
                break;
            }

            if (seen.Add(attachment.AbsolutePath))
            {
                result.Add(attachment);
            }
        }

        if (activeAttachment is not null &&
            result.Count < maxAttachments &&
            seen.Add(activeAttachment.AbsolutePath))
        {
            result.Add(activeAttachment);
        }

        var selectedIds = new HashSet<string>(result.Select(item => item.Id), StringComparer.Ordinal);
        var submittedPendingIds = pending
            .Where(item => selectedIds.Contains(item.Id))
            .Select(item => item.Id)
            .ToArray();
        return new SendAttachmentSelection(result, submittedPendingIds);
    }

    private static IReadOnlyList<string> GetIncludedPendingAttachmentIds(
        SendAttachmentSelection selection,
        ChatContextPayload payload)
    {
        var includedIds = new HashSet<string>(payload.IncludedAttachmentIds, StringComparer.Ordinal);
        return selection.SubmittedPendingIds.Where(includedIds.Contains).ToArray();
    }

    public void StopGeneration()
    {
        chatRequestStateMachine.Stop();
        lock (activeChatRequestSync)
        {
            stopRequestCount++;
            activeChatRequestCancellation?.Cancel();
            activeEmbeddedRequestCancellation?.Cancel();
        }
    }

    private async Task<ActiveChatResponse> SendCopilotMessageAsync(
        string accessToken,
        string conversationId,
        string message,
        CopilotChatSendOptions options,
        IReadOnlyList<string> submittedPendingIds,
        CancellationToken cancellationToken)
    {
        return await RunActiveChatRequestAsync(
            (requestToken, progress) => copilotChatAdapter.SendMessageAsync(
                accessToken,
                conversationId,
                message,
                options,
                requestToken,
                progress),
            submittedPendingIds,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<ActiveChatResponse> ContinueCopilotMessageAsync(
        string accessToken,
        string conversationId,
        bool streamResponses,
        CancellationToken cancellationToken)
    {
        return await RunActiveChatRequestAsync(
            (requestToken, progress) => copilotChatAdapter.ContinueAsync(
                accessToken,
                conversationId,
                requestToken,
                progress,
                streamResponses),
            Array.Empty<string>(),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<ActiveChatResponse> RunActiveChatRequestAsync(
        Func<CancellationToken, IProgress<string>, Task<string>> sendAsync,
        IReadOnlyList<string> submittedPendingIds,
        CancellationToken cancellationToken)
    {
        using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            disposeCancellation.Token);
        if (!chatRequestStateMachine.TryBegin(submittedPendingIds, requestCancellation.Token, out var requestState))
        {
            throw new InvalidOperationException("A chat request is already in progress.");
        }
        lock (activeChatRequestSync)
        {
            activeChatRequestCancellation = requestCancellation;
        }

        isStreaming = true;
        streamingResponseText = string.Empty;
        try
        {
            if (submittedPendingIds.Count > 0)
            {
                lock (pendingAttachmentsSync)
                {
                    if (!TryClaimPendingAttachments(pendingAttachments, submittedPendingIds))
                    {
                        throw new InvalidOperationException("A pending attachment was removed before the request was submitted.");
                    }
                }

                await PublishAttachmentStateAsync(ContextRelayLocalizedStrings.ReadyStatus).ConfigureAwait(false);
            }

            PublishStreamingState();
            var progress = new CallbackProgress(text =>
            {
                streamingResponseText = text ?? string.Empty;
                PublishStreamingState();
            });
            var response = await sendAsync(requestState.CancellationToken, progress).ConfigureAwait(false);
            return new ActiveChatResponse(response, requestState);
        }
        catch (OperationCanceledException) when (
            !cancellationToken.IsCancellationRequested &&
            !disposeCancellation.IsCancellationRequested &&
            requestState.CancellationToken.IsCancellationRequested)
        {
            // Only a user Stop becomes a stopped-generation result. Cancellation from extension
            // shutdown must stay an OperationCanceledException so no state refresh runs while
            // Dispose is tearing down the store, watcher, and gate.
            throw new ChatGenerationStoppedException();
        }
        finally
        {
            lock (activeChatRequestSync)
            {
                if (ReferenceEquals(activeChatRequestCancellation, requestCancellation))
                {
                    activeChatRequestCancellation = null;
                }
            }

            chatRequestStateMachine.Complete(requestState);

            isStreaming = false;
            streamingResponseText = string.Empty;
            PublishStreamingState();
        }
    }

    private static bool TryClaimPendingAttachments(
        List<ResolvedAttachment> pending,
        IReadOnlyList<string> submittedPendingIds)
    {
        var submitted = new HashSet<string>(submittedPendingIds, StringComparer.Ordinal);
        if (submitted.Count == 0)
        {
            return true;
        }

        var available = new HashSet<string>(pending.Select(item => item.Id), StringComparer.Ordinal);
        if (!submitted.IsSubsetOf(available))
        {
            return false;
        }

        pending.RemoveAll(item => submitted.Contains(item.Id));
        return true;
    }

    private void PublishStreamingState()
    {
        state.IsStreaming = isStreaming;
        state.StreamingResponseText = streamingResponseText;
        StateChanged?.Invoke(this, new ContextRelayStateChangedEventArgs(state, streamingOnly: true));
    }

    private static string AppendGroundingInstruction(string message, ChatContextPayload payload)
    {
        return payload.HasGroundingContext && !string.IsNullOrWhiteSpace(payload.GroundingInstruction)
            ? message + "\n\n" + payload.GroundingInstruction
            : message;
    }

    private void LogChatPayloadDiagnostics(string route, string prompt, ChatContextPayload payload)
    {
        var additionalContext = payload.SendOptions.AdditionalContext;
        var contextualFiles = payload.SendOptions.ContextualResources?.Files ?? Array.Empty<CopilotContextualFileResource>();
        logger.LogDiagnostic(
            $"[{route}] Outbound payload summary: promptLength={prompt.Length}, labels={payload.Labels.Count}, " +
            $"additionalContextCount={additionalContext.Count}, contextualFileCount={contextualFiles.Count}");
        for (var index = 0; index < additionalContext.Count; index++)
        {
            var context = additionalContext[index];
            logger.LogDiagnostic(
                $"[{route}] additionalContext[{index}] description={context.Description ?? "(none)"} textChars={context.Text.Length}");
        }

        for (var index = 0; index < contextualFiles.Count; index++)
        {
            logger.LogDiagnostic($"[{route}] contextualResources.files[{index}] uri={contextualFiles[index].Uri}");
        }
    }

    private async Task<string> AppendChatHistoryAsync(string userPrompt, string assistantReply, CancellationToken cancellationToken)
    {
        return await AppendChatHistoryAsync(userPrompt, assistantReply, kind: null, contextLabels: Array.Empty<string>(), cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> AppendChatHistoryAsync(
        string userPrompt,
        string assistantReply,
        string? kind,
        IReadOnlyList<string> contextLabels,
        CancellationToken cancellationToken,
        ChatRequestStateMachine.Request? requestState = null)
    {
        if (requestState is not null && !requestState.TryRecordHistory())
        {
            return string.Empty;
        }

        var assistantItem = CreateChatItem("assistant", assistantReply, kind, contextLabels);
        await sharedStore.AppendChatHistoryAsync(new[]
        {
            CreateChatItem("user", userPrompt),
            assistantItem
        }, cancellationToken).ConfigureAwait(false);

        return assistantItem.Id;
    }

    private SharedChatHistoryItem CreateChatItem(string role, string text, string? kind = null, IReadOnlyList<string>? contextLabels = null)
    {
        var metadata = new Dictionary<string, JsonElement>();
        if (!string.IsNullOrWhiteSpace(kind))
        {
            metadata["kind"] = JsonSerializer.SerializeToElement(kind);
        }

        if (contextLabels is { Count: > 0 })
        {
            metadata["contextLabels"] = JsonSerializer.SerializeToElement(contextLabels);
        }

        return new SharedChatHistoryItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Role = role,
            Text = text,
            Timestamp = DateTimeOffset.UtcNow.ToString("O"),
            Metadata = metadata
        };
    }

    private async Task<(SendAttachmentSelection Selection, ChatContextPayload Payload)> BuildSendContextAsync(
        IReadOnlyList<ResolvedFileMention> localFiles,
        ContextRelaySettingsSnapshot settings,
        IClientContext? clientContext,
        CancellationToken cancellationToken)
    {
        var snippets = await snippetRepository.GetAllAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        logger.LogDiagnostic($"chat context sources: pinnedSnippets={snippets.Count}, localFiles={localFiles.Count}, hasSearchSummary={!string.IsNullOrWhiteSpace(lastSearchSummary)}");
        var selection = await GetSendAttachmentsAsync(
            localFiles,
            settings,
            clientContext,
            cancellationToken).ConfigureAwait(false);
        var payload = await ChatContextPayloadBuilder.BuildAsync(
            selection.Attachments,
            snippets,
            SelectChatSearchSummary(lastSearchRoute, lastSearchSummary),
            cancellationToken).ConfigureAwait(false);
        payload.SendOptions.StreamResponses = settings.ChatStreamResponses;
        return (selection, payload);
    }

    private async Task<ContextRelayHostState> HandleChatCommandAsync(
        string originalInput,
        string message,
        string accessToken,
        IReadOnlyList<ResolvedFileMention> localFiles,
        ContextRelaySettingsSnapshot settings,
        IClientContext? clientContext,
        CancellationToken cancellationToken)
    {
        var conversationId = await EnsureCopilotConversationAsync(accessToken, cancellationToken).ConfigureAwait(false);
        copilotConversationAssistantItemId = null;
        // Build the payload only after token acquisition and conversation creation so attachments
        // reflect the file state at the actual send boundary.
        var (attachmentSelection, contextPayload) = await BuildSendContextAsync(
            localFiles,
            settings,
            clientContext,
            cancellationToken).ConfigureAwait(false);
        var requestMessage = AppendGroundingInstruction(message, contextPayload);
        LogChatPayloadDiagnostics("chat", requestMessage, contextPayload);
        var includedPendingIds = GetIncludedPendingAttachmentIds(attachmentSelection, contextPayload);
        var response = await SendCopilotMessageAsync(
            accessToken,
            conversationId,
            requestMessage,
            contextPayload.SendOptions,
            includedPendingIds,
            cancellationToken).ConfigureAwait(false);
        var reply = response.Text;
        if (string.IsNullOrWhiteSpace(reply))
        {
            throw new InvalidOperationException("Microsoft 365 Copilot returned an empty response.");
        }

        var normalizedReply = NormalizeAssistantReplyForDisplay(RouteTarget.Chat, requestMessage, reply);
        copilotConversationAssistantItemId = await AppendChatHistoryAsync(
            message,
            normalizedReply,
            "chat",
            contextPayload.Labels,
            cancellationToken,
            response.RequestState).ConfigureAwait(false);
        logger.LogInformation("Handled plain chat with Microsoft 365 Copilot.");
        // Labels also cover the search summary, which is orientation rather than explicit context.
        // Report only the attachments and pinned snippets that the payload actually included.
        var explicitContextCount = contextPayload.IncludedAttachmentIds.Count + contextPayload.IncludedPinnedSnippetCount;
        var chatStatus = explicitContextCount == 0
            ? ContextRelayLocalizedStrings.ChatReplyShownStatus
            : ContextRelayLocalizedStrings.GetChatReplyShownWithContextStatus(explicitContextCount);
        return await RefreshStateCoreAsync(
            AddCopilotIntegrityWarningIfNeeded(chatStatus),
            originalInput,
            cancellationToken).ConfigureAwait(false);
    }

    private void RecordManualContinuationDiagnostics(string stitchedResponse, CopilotChatResponseDiagnostics continuationDiagnostics)
    {
        var integrity = CopilotResponseIntegrityChecker.Evaluate(stitchedResponse);
        // A stream that was interrupted (timed out or failed mid-transfer) after yielding a
        // valid-looking snapshot still means the response may be incomplete, even when the
        // stitched text itself passes the integrity check. Preserve that signal instead of
        // overwriting it with the stitched-text heuristic alone.
        var mayBeIncomplete = continuationDiagnostics.MayBeIncomplete || integrity.IsLikelyTruncated;
        var reason = integrity.IsLikelyTruncated ? integrity.Reason : continuationDiagnostics.TruncationReason;
        copilotChatAdapter.SetLastResponseDiagnostics(new CopilotChatResponseDiagnostics(
            continuationDiagnostics.MessageCount,
            continuationDiagnostics.PartLengths,
            stitchedResponse.Length,
            continuationDiagnostics.ContinuationRounds,
            continuationDiagnostics.TruncationDetected || mayBeIncomplete,
            mayBeIncomplete,
            reason,
            continuationDiagnostics.StreamEventCount));
    }

    private string AddCopilotIntegrityWarningIfNeeded(string status)
    {
        return copilotChatAdapter.LastResponseDiagnostics.MayBeIncomplete
            ? ContextRelayLocalizedStrings.GetCopilotResponseMayBeIncompleteStatus(status)
            : status;
    }

    private async Task<ContextRelayHostState> HandleWorkIqCommandAsync(
        string originalInput,
        string query,
        ContextRelayAuthSettings authSettings,
        ContextRelaySettingsSnapshot settings,
        IReadOnlyList<ResolvedFileMention> localFiles,
        CancellationToken cancellationToken)
    {
        if (localFiles.Count > 0 && !settings.AllowLocalFileContextForWorkIq)
        {
            return await RefreshStateCoreAsync(ContextRelayLocalizedStrings.WorkIqLocalFileContextDisabledStatus, originalInput, cancellationToken, isError: true).ConfigureAwait(false);
        }

        ContextRelayAccessToken token;
        try
        {
            token = await authProvider.Value.GetWorkIqAccessTokenAsync(authSettings, cancellationToken).ConfigureAwait(false);
        }
        catch (ContextRelayAuthenticationException ex)
        {
            logger.LogError("Work IQ authentication failed.", ex);
            return await RefreshStateCoreAsync(ex.Message, originalInput, cancellationToken, isError: true).ConfigureAwait(false);
        }

        var workIqQuery = localFiles.Count == 0
            ? query
            : await FileContextPromptBuilder.BuildWorkIqPromptAsync(query, localFiles, cancellationToken).ConfigureAwait(false);
        logger.LogDiagnostic(
            $"/workiq outbound summary: localFileCount={localFiles.Count}, queryLength={query.Length}, composedQueryLength={workIqQuery.Length}");
        var reply = await workIqAdapter
            .SendMessageAsync(token.AccessToken, workIqQuery, workIqContextId, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(reply.Text))
        {
            throw new InvalidOperationException("Work IQ returned an empty response.");
        }

        if (!string.IsNullOrWhiteSpace(reply.ContextId))
        {
            workIqContextId = reply.ContextId;
        }

        var contextLabels = localFiles.Select(file => ContextRelayLocalizedStrings.GetLocalFileContextLabel(file.RelativePath)).ToArray();
        await AppendChatHistoryAsync(query, reply.Text.Trim(), "workiq", contextLabels, cancellationToken).ConfigureAwait(false);
        logger.LogInformation("Handled /workiq with Work IQ.");
        return await RefreshStateCoreAsync(ContextRelayLocalizedStrings.WorkIqReplyShownStatus, originalInput, cancellationToken).ConfigureAwait(false);
    }

    private async Task<FilePromptContext?> ResolveFilePromptAsync(
        string rawPrompt,
        string fallbackPrompt,
        string originalInput,
        int maxFileMentions,
        CancellationToken cancellationToken)
    {
        var candidates = FileMentionResolver.ExtractCandidates(rawPrompt);
        if (candidates.Count == 0)
        {
            logger.LogDiagnostic("No #file mention candidates detected in prompt.");
            return new FilePromptContext(fallbackPrompt, Array.Empty<ResolvedFileMention>());
        }

        logger.LogDiagnostic($"Detected {candidates.Count} #file mention candidate(s): {string.Join(", ", candidates.Select(candidate => candidate.RawPath))}");
        var workspaceRoots = await packageServices.GetWorkspaceRootsAsync(cancellationToken).ConfigureAwait(false);
        logger.LogDiagnostic(
            $"Workspace roots for mention resolution: count={workspaceRoots.Count}, values={string.Join(" | ", workspaceRoots.Take(5))}" +
            (workspaceRoots.Count > 5 ? " | ..." : string.Empty));
        var resolution = FileMentionResolver.Resolve(rawPrompt, workspaceRoots, maxFileMentions);
        logger.LogDiagnostic(
            $"Mention resolution result: localFiles={resolution.Files.Count}, errors={resolution.Errors.Count}, cleanedPromptLength={resolution.CleanedPrompt.Length}");
        if (resolution.Errors.Count > 0)
        {
            foreach (var error in resolution.Errors)
            {
                logger.LogDiagnostic($"Mention resolution error: code={error.Code}, detail={error.Detail}");
            }

            return await RefreshFilePromptErrorAsync(
                GetFileMentionResolutionErrorMessage(resolution.Errors[0], maxFileMentions),
                originalInput,
                cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(resolution.CleanedPrompt))
        {
            logger.LogDiagnostic("Mention resolution produced an empty prompt after removing #file mentions.");
            return await RefreshFilePromptErrorAsync(ContextRelayLocalizedStrings.FileMentionPromptEmptyStatus, originalInput, cancellationToken).ConfigureAwait(false);
        }

        if (resolution.Files.Count > 0)
        {
            logger.LogDiagnostic($"Resolved local files: {string.Join(", ", resolution.Files.Select(file => file.RelativePath))}");
        }

        return new FilePromptContext(resolution.CleanedPrompt, resolution.Files);
    }

    private async Task<FilePromptContext?> RefreshFilePromptErrorAsync(string message, string originalInput, CancellationToken cancellationToken)
    {
        await RefreshStateCoreAsync(message, originalInput, cancellationToken, isError: true).ConfigureAwait(false);
        return null;
    }

    private static string GetFileMentionResolutionErrorMessage(FileMentionResolutionError error, int maxFileMentions)
    {
        return error.Code switch
        {
            FileMentionErrorCode.WorkspaceUnavailable => ContextRelayLocalizedStrings.FileMentionWorkspaceUnavailableStatus,
            FileMentionErrorCode.MentionLimitReached => ContextRelayLocalizedStrings.GetFilePickerMentionLimitReachedStatus(maxFileMentions),
            FileMentionErrorCode.NotFound => ContextRelayLocalizedStrings.GetFileMentionNotFoundStatus(error.Detail ?? string.Empty),
            FileMentionErrorCode.OutsideWorkspace => ContextRelayLocalizedStrings.GetFileMentionOutsideWorkspaceStatus(error.Detail ?? string.Empty),
            FileMentionErrorCode.AmbiguousPath => ContextRelayLocalizedStrings.GetFileMentionAmbiguousStatus(error.Detail ?? string.Empty),
            FileMentionErrorCode.UnsupportedFileType => ContextRelayLocalizedStrings.GetFileMentionUnsupportedFileTypeStatus(error.Detail ?? string.Empty),
            _ => ContextRelayLocalizedStrings.FileMentionWorkspaceUnavailableStatus
        };
    }

    private async Task<string> EnsureCopilotConversationAsync(string accessToken, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(copilotConversationId))
        {
            return copilotConversationId!;
        }

        copilotConversationId = await copilotChatAdapter.CreateConversationAsync(accessToken, cancellationToken).ConfigureAwait(false);
        return copilotConversationId;
    }

    private async Task OpenAskPreviewAsync(
        string query,
        AskPreviewDocument previewDocument,
        ContextRelaySettingsSnapshot settings,
        CancellationToken cancellationToken)
    {
        var targetContext = await TryResolveCreatedFileTargetContextAsync(cancellationToken).ConfigureAwait(false);
        if (targetContext is null)
        {
            await RefreshStateAsync(ContextRelayLocalizedStrings.CreatedFilesFolderSelectionCanceledStatus).ConfigureAwait(false);
            return;
        }

        var outputDirectory = ResolveOutputDirectory(settings, targetContext.Value.RootDirectory);
        Directory.CreateDirectory(outputDirectory);
        var fileExtension = AskPreviewLanguageDetector.GetFileExtension(previewDocument.LanguageId);
        var fileName = ContextRelayLocalizedStrings.GetAskPreviewDocumentTitle(query, fileExtension);
        var filePath = Path.Combine(outputDirectory, fileName);
        await WriteAllTextAsync(filePath, previewDocument.Content, cancellationToken).ConfigureAwait(false);
        await RegisterCreatedFilesAsync(new[] { filePath }, targetContext.Value, cancellationToken).ConfigureAwait(false);
        await packageServices.OpenDocumentAsync(filePath, cancellationToken).ConfigureAwait(false);
    }

    private async Task RefreshStateAsync(string statusMessage, bool isError = false)
    {
        await gate.ExecuteAsync(async () =>
        {
            await RefreshStateCoreAsync(statusMessage, GetDraftQueryText(), CancellationToken.None, isError).ConfigureAwait(false);
        }, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<ContextRelayHostState> RefreshStateCoreAsync(string statusMessage, string queryText, CancellationToken cancellationToken, bool isError = false)
    {
        UpdateDraftQueryText(queryText);
        var chatHistory = await sharedStore.GetChatHistoryAsync(cancellationToken).ConfigureAwait(false);
        var snippets = await snippetRepository.GetAllAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        var workspaceRoot = await packageServices.GetSolutionRootAsync(cancellationToken).ConfigureAwait(false);
        var workspaceFiles = await packageServices.GetWorkspaceFilesAsync(cancellationToken).ConfigureAwait(false);
        var handoffIndex = await sharedStore.GetHandoffIndexAsync(cancellationToken).ConfigureAwait(false);
        var effectiveQueryText = GetDraftQueryText();
        ResolvedAttachment[] pendingAttachmentSnapshot;
        lock (pendingAttachmentsSync)
        {
            pendingAttachmentSnapshot = pendingAttachments.Select(item => item.Clone()).ToArray();
        }

        string? signedInUser = state.SignedInUser;
        if (shouldResolveSignedInUser)
        {
            shouldResolveSignedInUser = false;
            signedInUser = await TryGetSignedInUserAsync(cancellationToken).ConfigureAwait(false);
        }

        if (lastSearchRoute is not null)
        {
            // Every state publish rebuilds the summary from the cached route/results (always consistent
            // with each other here, since both are only ever mutated together while gate is held, the same
            // as this read). This keeps it cheap to reason about correctness-wise — it is always current —
            // at the cost of some redundant recomputation on state changes unrelated to language, and it is
            // what makes the summary follow a UI language change regardless of which caller (automatic
            // refresh, an explicit English/Japanese choice, or an Options save reaching an open tool
            // window) triggered this publish.
            lastSearchSummary = BuildSearchSummary(lastSearchRoute, currentSearchResults);
        }

        // Read the file directly: GetSettingsSnapshotAsync also applies the UI language as a side effect,
        // which a state publish must not do.
        var embeddedActivation = ContextRelaySettingsStore.TryLoadSettings(out var currentSettings)
            ? EmbeddedActivation.Evaluate(currentSettings)
            : null;
        var selectedEmbeddedSource = embeddedActivation?.ResolveSource(selectedEmbeddedContainerTypeId);

        state = new ContextRelayHostState
        {
            QueryText = effectiveQueryText,
            HelpText = ContextRelayLocalizedStrings.GetHelpTextForQuery(effectiveQueryText),
            StatusMessage = statusMessage,
            IsStatusError = isError,
            SignedInUser = signedInUser,
            LastHandoffPath = ResolveHandoffPath(workspaceRoot, handoffIndex),
            SearchResults = currentSearchResults,
            Snippets = snippets,
            ChatHistory = chatHistory,
            ContinuableCopilotAssistantItemId = copilotConversationAssistantItemId,
            SearchSummary = lastSearchSummary ?? string.Empty,
            WorkspaceFiles = workspaceFiles,
            IsStreaming = isStreaming,
            StreamingResponseText = streamingResponseText,
            PendingAttachments = pendingAttachmentSnapshot,
            IsEmbeddedActive = embeddedActivation?.IsActive ?? state.IsEmbeddedActive,
            EmbeddedSources = embeddedActivation?.ValidSources ?? state.EmbeddedSources,
            SelectedEmbeddedContainerTypeId = embeddedActivation is null ? state.SelectedEmbeddedContainerTypeId : selectedEmbeddedSource?.ContainerTypeId,
            LastSelectedEmbeddedContainerTypeId = lastSelectedEmbeddedContainerTypeId,
            EmbeddedInvalidSourceCount = embeddedActivation?.InvalidSourceCount ?? state.EmbeddedInvalidSourceCount
        };

        StateChanged?.Invoke(this, new ContextRelayStateChangedEventArgs(state));
        return state;
    }

    /// <summary>
    /// Sets the Embedded source for the next /embedded request. Null clears the selection (Esc in the
    /// selector), after which a submit with several sources asks the user to choose instead of sending.
    /// </summary>
    public async Task<ContextRelayHostState> SelectEmbeddedSourceAsync(string? containerTypeId, CancellationToken cancellationToken = default)
    {
        return await gate.ExecuteAsync<ContextRelayHostState>(async () =>
        {
            if (EmbeddedSourceValidator.TryNormalizeContainerTypeId(containerTypeId, out var normalized))
            {
                selectedEmbeddedContainerTypeId = normalized;
                lastSelectedEmbeddedContainerTypeId = normalized;
            }
            else
            {
                selectedEmbeddedContainerTypeId = null;
            }

            return await RefreshStateCoreAsync(state.StatusMessage, GetDraftQueryText(), cancellationToken, state.IsStatusError).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ContextRelayHostState> HandleEmbeddedCommandAsync(
        string originalInput,
        SlashCommandParseResult route,
        int stopRequestsAtSubmission,
        CancellationToken cancellationToken)
    {
        var requestGeneration = embeddedSearchService.Generation;
        var settings = await packageServices.GetSettingsSnapshotAsync(cancellationToken).ConfigureAwait(false);
        logger.SetDebugLoggingEnabled(settings.EnableGraphDebugLogging, settings.EnableWorkIqDebugLogging);
        // Settings and account observations may themselves advance the generation. Adopt only those
        // changes made by this request, never an invalidation that occurred during an await.
        if (!embeddedSearchService.TryRunIfCurrent(requestGeneration, () =>
        {
            if (ObserveEmbeddedSettings(settings))
            {
                StripEmbeddedResults();
            }

            requestGeneration = embeddedSearchService.Generation;
        }))
        {
            return await RefreshStateCoreAsync(ContextRelayLocalizedStrings.EmbeddedResultsDiscardedStatus, originalInput, cancellationToken).ConfigureAwait(false);
        }

        var activation = EmbeddedActivation.Evaluate(settings);
        var validation = EmbeddedQueryValidator.Validate(activation, selectedEmbeddedContainerTypeId, route.Query, settings.MaxResults);
        logger.LogDiagnostic($"SubmitQuery target={route.Target} embeddedValidation={validation.Error} activation={validation.ActivationStatus} queryLength={validation.Query.Length}");
        if (!validation.IsValid)
        {
            return await RefreshStateCoreAsync(GetEmbeddedValidationStatus(validation), originalInput, cancellationToken, isError: true).ConfigureAwait(false);
        }

        var source = validation.Source!;
        selectedEmbeddedContainerTypeId = source.ContainerTypeId;
        lastSelectedEmbeddedContainerTypeId = source.ContainerTypeId;

        var authSettings = settings.ToAuthSettings();
        graphClient.BaseUrl = authSettings.GraphEndpoint;
        shouldResolveSignedInUser = true;
        // Stop covers consent and token acquisition as well as the Retrieval request.
        using var requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, disposeCancellation.Token);
        lock (activeChatRequestSync)
        {
            activeEmbeddedRequestCancellation = requestCancellation;
        }

        EmbeddedSearchOutcome outcome;
        try
        {
            ContextRelayAccessToken token;
            try
            {
                // A Stop clicked before this point must not open a consent prompt.
                if (Volatile.Read(ref stopRequestCount) != stopRequestsAtSubmission)
                {
                    await requestCancellation.CancelAsync().ConfigureAwait(false);
                }

                requestCancellation.Token.ThrowIfCancellationRequested();
                token = await authProvider.Value.GetEmbeddedAccessTokenAsync(authSettings, requestCancellation.Token).ConfigureAwait(false);
            }
            catch (ContextRelayAuthenticationException ex)
            {
                requestCancellation.Token.ThrowIfCancellationRequested();
                logger.LogError("SharePoint Embedded authentication failed.", ex);
                var status = ex.ErrorCode == ContextRelayAuthenticationErrorCode.EmbeddedConsentRequired
                    ? ContextRelayLocalizedStrings.GetEmbeddedConsentRequiredStatus(ex.InnerException?.Message ?? ex.Message)
                    : ex.Message;
                return await RefreshStateCoreAsync(status, originalInput, cancellationToken, isError: true).ConfigureAwait(false);
            }

            // A provider can finish concurrently with Stop, or return a cached token without observing it.
            requestCancellation.Token.ThrowIfCancellationRequested();
            if (!embeddedSearchService.TryRunIfCurrent(requestGeneration, () =>
            {
                ObserveEmbeddedAccount(token.Account);
                embeddedSearchService.ConfigureCache(settings.CacheTtlSeconds, settings.CacheMaxEntries);
                requestGeneration = embeddedSearchService.Generation;
            }))
            {
                return await RefreshStateCoreAsync(ContextRelayLocalizedStrings.EmbeddedResultsDiscardedStatus, originalInput, cancellationToken).ConfigureAwait(false);
            }

            outcome = await embeddedSearchService.SearchAsync(
                new EmbeddedSearchRequest
                {
                    ExpectedGeneration = requestGeneration,
                    AccessToken = token.AccessToken,
                    AccountKey = token.Account?.HomeAccountId ?? string.Empty,
                    EndpointKey = $"{settings.CloudEnvironment}|{authSettings.GraphEndpoint}",
                    Source = source,
                    Query = validation.Query,
                    MaxResults = validation.MaxResults
                },
                requestCancellation.Token).ConfigureAwait(false);
            requestCancellation.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (
            requestCancellation.IsCancellationRequested &&
            !cancellationToken.IsCancellationRequested &&
            !disposeCancellation.IsCancellationRequested)
        {
            logger.LogInformation("SharePoint Embedded search was stopped by the user.");
            return await RefreshStateCoreAsync(ContextRelayLocalizedStrings.EmbeddedSearchStoppedStatus, originalInput, cancellationToken).ConfigureAwait(false);
        }
        catch (EmbeddedRetrievalException ex)
        {
            logger.LogError($"SharePoint Embedded search failed ({ex.Kind}).", ex);
            return await RefreshStateCoreAsync(GetEmbeddedErrorStatus(ex), originalInput, cancellationToken, isError: true).ConfigureAwait(false);
        }
        finally
        {
            lock (activeChatRequestSync)
            {
                activeEmbeddedRequestCancellation = null;
            }
        }

        var results = outcome.Items.ToArray();
        var wasPublished = !outcome.IsStale && embeddedSearchService.TryRunIfCurrent(
            outcome.Generation,
            () =>
            {
                currentSearchResults = results;
                lastSearchRoute = route;
            });
        if (!wasPublished)
        {
            logger.LogInformation("Discarded a SharePoint Embedded response that arrived after its results were invalidated.");
            return await RefreshStateCoreAsync(ContextRelayLocalizedStrings.EmbeddedResultsDiscardedStatus, originalInput, cancellationToken).ConfigureAwait(false);
        }

        await AppendSearchHistoryAsync(originalInput, results, cancellationToken).ConfigureAwait(false);
        logger.LogInformation($"SharePoint Embedded search completed with {results.Length} result(s){(outcome.FromCache ? " from cache" : string.Empty)}.");
        return await RefreshStateCoreAsync(
            results.Length == 0
                ? ContextRelayLocalizedStrings.GetEmbeddedNoResultsStatus(source.Name)
                : ContextRelayLocalizedStrings.GetEmbeddedFoundResultsStatus(results.Length, source.Name),
            originalInput,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Records the settings that scope Embedded results. Returns true, after invalidating the Embedded
    /// cache, when they changed since the last observation. The first observation only records them.
    /// </summary>
    private bool ObserveEmbeddedSettings(ContextRelaySettingsSnapshot settings)
    {
        var fingerprint = EmbeddedActivation.BuildInvalidationFingerprint(settings);
        var previous = Interlocked.Exchange(ref embeddedSettingsFingerprint, fingerprint);
        if (previous is null || string.Equals(previous, fingerprint, StringComparison.Ordinal))
        {
            return false;
        }

        embeddedSearchService.Invalidate();
        return true;
    }

    /// <summary>Invalidates Embedded results when the signed-in account changed (sign-in, sign-out, or switch).</summary>
    private void ObserveEmbeddedAccount(ContextRelayAccountInfo? account)
    {
        if (embeddedSearchService.ObserveAccount(account?.HomeAccountId))
        {
            StripEmbeddedResults();
        }
    }

    /// <summary>Drops displayed Embedded results and their summary. Callers hold gate.</summary>
    private void StripEmbeddedResults()
    {
        if (currentSearchResults.Any(item => item.Source == ContextSource.SharePointEmbedded))
        {
            currentSearchResults = currentSearchResults.Where(item => item.Source != ContextSource.SharePointEmbedded).ToArray();
        }

        if (lastSearchRoute?.Target == RouteTarget.SharePointEmbedded)
        {
            lastSearchRoute = null;
            lastSearchSummary = null;
        }
    }

    private async Task RemoveEmbeddedResultsAsync(string statusMessage)
    {
        await gate.ExecuteAsync(async () =>
        {
            var hadEmbeddedResults = lastSearchRoute?.Target == RouteTarget.SharePointEmbedded ||
                currentSearchResults.Any(item => item.Source == ContextSource.SharePointEmbedded);
            StripEmbeddedResults();
            await RefreshStateCoreAsync(hadEmbeddedResults ? statusMessage : state.StatusMessage, GetDraftQueryText(), CancellationToken.None, isError: !hadEmbeddedResults && state.IsStatusError).ConfigureAwait(false);
        }, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// The search summary passed to Copilot as additional context. Embedded results never go there
    /// automatically; only pins the user chose are sent.
    /// </summary>
    internal static string? SelectChatSearchSummary(SlashCommandParseResult? route, string? summary)
    {
        return route?.Target == RouteTarget.SharePointEmbedded ? null : summary;
    }

    private static string GetEmbeddedValidationStatus(EmbeddedQueryValidationResult validation)
    {
        return validation.Error switch
        {
            EmbeddedQueryError.NotActive => validation.ActivationStatus switch
            {
                EmbeddedActivationStatus.UnsupportedCloud => ContextRelayLocalizedStrings.EmbeddedUnsupportedCloudStatus,
                EmbeddedActivationStatus.NoValidSources => ContextRelayLocalizedStrings.EmbeddedNoValidSourcesStatus,
                _ => ContextRelayLocalizedStrings.EmbeddedDisabledStatus
            },
            EmbeddedQueryError.SourceNotSelected => ContextRelayLocalizedStrings.EmbeddedSourceNotSelectedStatus,
            EmbeddedQueryError.QueryEmpty => ContextRelayLocalizedStrings.EmbeddedQueryEmptyStatus,
            EmbeddedQueryError.QueryTooLong => ContextRelayLocalizedStrings.GetEmbeddedQueryTooLongStatus(validation.Query.Length, RetrievalClient.MaxQueryLength),
            _ => ContextRelayLocalizedStrings.ReadyStatus
        };
    }

    private static string GetEmbeddedErrorStatus(EmbeddedRetrievalException exception)
    {
        return exception.Kind switch
        {
            EmbeddedRetrievalErrorKind.BadRequest => ContextRelayLocalizedStrings.EmbeddedBadRequestStatus,
            EmbeddedRetrievalErrorKind.Unauthorized => ContextRelayLocalizedStrings.EmbeddedUnauthorizedStatus,
            EmbeddedRetrievalErrorKind.Forbidden => ContextRelayLocalizedStrings.EmbeddedForbiddenStatus,
            EmbeddedRetrievalErrorKind.NotFound => ContextRelayLocalizedStrings.EmbeddedNotFoundStatus,
            EmbeddedRetrievalErrorKind.Throttled => ContextRelayLocalizedStrings.EmbeddedThrottledStatus,
            _ => ContextRelayLocalizedStrings.GetEmbeddedRequestFailedStatus(exception.Message)
        };
    }

    private string GetDraftQueryText()
    {
        lock (draftQuerySync)
        {
            return draftQueryText;
        }
    }

    private async Task<string?> TryGetSignedInUserAsync(CancellationToken cancellationToken)
    {
        var settings = await packageServices.GetSettingsSnapshotAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(settings.ClientId))
        {
            ObserveEmbeddedAccount(null);
            return null;
        }

        try
        {
            var account = await authProvider.Value.GetAccountAsync(settings.ToAuthSettings(), cancellationToken).ConfigureAwait(false);
            ObserveEmbeddedAccount(account);
            return account?.Username;
        }
        catch (Exception ex)
        {
            logger.LogWarning($"Unable to read cached account: {ex.Message}");
            return null;
        }
    }

    private async Task SyncDebugLoggingOptionsAsync(CancellationToken cancellationToken)
    {
        var settings = await packageServices.GetSettingsSnapshotAsync(cancellationToken).ConfigureAwait(false);
        logger.SetDebugLoggingEnabled(settings.EnableGraphDebugLogging, settings.EnableWorkIqDebugLogging);
    }

    private static IReadOnlyList<ContextSource> GetEnabledSources(SlashCommandParseResult route, ContextRelaySettingsSnapshot settings)
    {
        var sources = new List<ContextSource>();
        foreach (var source in route.TargetSources)
        {
            if (IsEnabled(source, settings))
            {
                sources.Add(source);
            }
        }

        if (route.SearchScope == SearchScope.All && settings.ConnectorsEnabled)
        {
            sources.Add(ContextSource.Connectors);
        }

        return sources;
    }

    private static string NormalizeAssistantReplyForDisplay(RouteTarget routeTarget, string prompt, string reply)
    {
        if (routeTarget is not (RouteTarget.Chat or RouteTarget.Ask))
        {
            return reply.Trim();
        }

        var previewDocument = AskPreviewLanguageDetector.Detect(prompt, reply);
        return previewDocument.Content.Trim();
    }

    private static bool IsEnabled(ContextSource source, ContextRelaySettingsSnapshot settings)
    {
        return source switch
        {
            ContextSource.Mail => settings.MailEnabled,
            ContextSource.Teams => settings.TeamsEnabled,
            ContextSource.SharePoint => settings.SharePointEnabled,
            ContextSource.OneDrive => settings.OneDriveEnabled,
            ContextSource.Connectors => settings.ConnectorsEnabled,
            ContextSource.OneNote => settings.OneNoteEnabled,
            ContextSource.Planner => settings.PlannerEnabled,
            ContextSource.Todo => settings.TodoEnabled,
            _ => false
        };
    }

    private static string BuildSearchSummary(SlashCommandParseResult route, IReadOnlyList<ContextItem> results)
    {
        var lines = new List<string>
        {
            ContextRelayLocalizedStrings.GetSearchSummaryLatestQuery(route.Query),
            string.Empty
        };

        if (route.SourceCommandNames.Count > 0)
        {
            var requestedSources = route.SourceCommandNames
                .Select(commandName => commandName.TrimStart('/'))
                .Select(SourcePresentation.GetSourceLabel)
                .ToArray();
            lines.Add(ContextRelayLocalizedStrings.GetSearchSummaryRequestedSources(string.Join(", ", requestedSources)));
            lines.Add(string.Empty);
        }

        if (results.Count == 0)
        {
            lines.Add(ContextRelayLocalizedStrings.GetSearchSummaryNoResultsBullet);
            return string.Join(Environment.NewLine, lines);
        }

        lines.Add(ContextRelayLocalizedStrings.GetSearchSummaryTotalResults(results.Count));
        lines.Add(string.Empty);

        foreach (var group in results.GroupBy(item => ContextSourceSchema.ToSchemaValue(item.Source), StringComparer.OrdinalIgnoreCase))
        {
            var titles = group
                .Take(3)
                .Select(item => string.IsNullOrWhiteSpace(item.Title) ? ContextRelayLocalizedStrings.GetSearchSummaryUntitled : item.Title)
                .ToArray();
            var cacheSummary = group.Any(item => item.Cache?.Hit == true)
                ? ContextRelayLocalizedStrings.GetSearchSummaryCachedSuffix
                : string.Empty;
            var titleSummary = titles.Length > 0
                ? ContextRelayLocalizedStrings.GetSearchSummaryTopItems(string.Join("; ", titles))
                : string.Empty;
            lines.Add(ContextRelayLocalizedStrings.GetSearchSummarySourceLine(
                SourcePresentation.GetSourceLabel(group.Key),
                group.Count(),
                cacheSummary,
                titleSummary));
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static string BuildHandoffPrompt(string handoffPath)
    {
        return string.Join(
            Environment.NewLine,
            "Please review the handoff document at the path below and help me continue development.",
            $"Handoff document: {handoffPath}",
            string.Empty,
            "Use the context in HANDOFF.md to understand current decisions, open questions,",
            "next tasks, and relevant snippets from Microsoft 365. Then help me plan next steps.");
    }

    private static string? ExtractCommand(string queryText)
    {
        if (!queryText.StartsWith("/", StringComparison.Ordinal))
        {
            return null;
        }

        var whitespaceIndex = queryText.IndexOf(' ');
        return whitespaceIndex >= 0 ? queryText.Substring(0, whitespaceIndex) : queryText;
    }

    private static string? ResolveHandoffPath(string? workspaceRoot, IReadOnlyList<SharedHandoffIndexItem> handoffIndex)
    {
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            return null;
        }

        var match = handoffIndex.FirstOrDefault(item => string.Equals(item.WorkspaceRoot, workspaceRoot, StringComparison.OrdinalIgnoreCase));
        if (match?.Docs?.Handoff is { Length: > 0 } relativeHandoff)
        {
            return Path.Combine(workspaceRoot, relativeHandoff.Replace('/', Path.DirectorySeparatorChar));
        }

        return null;
    }

    private static ContextItem[] CloneItems(IEnumerable<ContextItem> items, bool cacheHit, DateTimeOffset? storedAt, int ttlSeconds)
    {
        return items.Select(item =>
        {
            var clone = CloneItem(item);
            clone.Cache = new ContextItemCacheInfo
            {
                Hit = cacheHit,
                StoredAt = storedAt?.ToString("O"),
                TtlSeconds = ttlSeconds
            };
            return clone;
        }).ToArray();
    }

    private static ContextItem CloneItem(ContextItem item)
    {
        return new ContextItem
        {
            Source = item.Source,
            Title = item.Title,
            Snippet = item.Snippet,
            Url = item.Url,
            Timestamp = item.Timestamp,
            Relevance = item.Relevance,
            Cache = new ContextItemCacheInfo
            {
                Hit = item.Cache.Hit,
                StoredAt = item.Cache.StoredAt,
                TtlSeconds = item.Cache.TtlSeconds
            },
            Metadata = new Dictionary<string, string>(item.Metadata),
            Extracts = item.Extracts.Select(extract => extract.Clone()).ToList()
        };
    }

    private static DateTimeOffset ParseTimestamp(string? value)
    {
        return DateTimeOffset.TryParse(value, out var parsed) ? parsed : DateTimeOffset.MinValue;
    }

    private async Task CopyTextToClipboardAsync(string text, string statusMessage, CancellationToken cancellationToken)
    {
        await packageServices.CopyTextToClipboardAsync(text, cancellationToken).ConfigureAwait(false);
        await RefreshStateAsync(statusMessage).ConfigureAwait(false);
    }

    private static string ResolveOutputDirectory(ContextRelaySettingsSnapshot settings, string rootDirectory)
    {
        var outputDirectory = string.IsNullOrWhiteSpace(settings.OutputDirectory) ? ".contextrelay" : settings.OutputDirectory;
        if (Path.IsPathRooted(outputDirectory))
        {
            return Path.GetFullPath(outputDirectory);
        }

        return Path.GetFullPath(Path.Combine(rootDirectory, outputDirectory));
    }

    private async Task RegisterCreatedFilesAsync(
        IReadOnlyList<string> filePaths,
        CreatedFileTargetContext targetContext,
        CancellationToken cancellationToken)
    {
        if (filePaths.Count == 0)
        {
            return;
        }

        if (!targetContext.ShouldAddToSolutionExplorer)
        {
            return;
        }

        var addedCount = await packageServices.TryAddFilesToSolutionAsync(filePaths, cancellationToken).ConfigureAwait(false);
        if (addedCount > 0)
        {
            logger.LogInformation($"Added {addedCount} ContextRelay-created file(s) to Solution Explorer.");
            return;
        }

        logger.LogInformation(
            "ContextRelay created files on disk, but automatic Solution Explorer registration is not available in the current workspace.");
    }

    private async Task<CreatedFileTargetContext?> TryResolveCreatedFileTargetContextAsync(CancellationToken cancellationToken)
    {
        var initialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var targetContext = await ResolveCreatedFileTargetContextAsync(
            packageServices.GetSolutionRootAsync,
            packageServices.PickWorkspaceFolderAsync,
            initialDirectory,
            cancellationToken).ConfigureAwait(false);
        if (targetContext is { FolderWasSelected: true } selectedTarget)
        {
            logger.LogInformation($"Selected '{selectedTarget.RootDirectory}' as the target folder for ContextRelay-created files.");
        }

        return targetContext;
    }

    private static async Task<CreatedFileTargetContext?> ResolveCreatedFileTargetContextAsync(
        Func<CancellationToken, Task<string?>> getSolutionRootAsync,
        Func<string?, CancellationToken, Task<string?>> pickFolderAsync,
        string? initialDirectory,
        CancellationToken cancellationToken)
    {
        var workspaceRoot = await getSolutionRootAsync(cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(workspaceRoot))
        {
            var fullRoot = Path.GetFullPath(workspaceRoot);
            if (Directory.Exists(fullRoot))
            {
                return new CreatedFileTargetContext(fullRoot, ShouldAddToSolutionExplorer: true, FolderWasSelected: false);
            }
        }

        var selectedFolder = await pickFolderAsync(initialDirectory, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(selectedFolder))
        {
            return null;
        }

        return new CreatedFileTargetContext(Path.GetFullPath(selectedFolder), ShouldAddToSolutionExplorer: false, FolderWasSelected: true);
    }

    private static string FormatContextItemForClipboard(ContextItem item)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"### {item.Title}");
        builder.AppendLine($"- Source: {DescribeSource(item)}");
        if (!string.IsNullOrWhiteSpace(item.Timestamp))
        {
            builder.AppendLine($"- Timestamp: {item.Timestamp}");
        }

        if (!string.IsNullOrWhiteSpace(item.Url))
        {
            builder.AppendLine($"- Link: {item.Url}");
        }

        builder.AppendLine();
        builder.AppendLine(GetItemBody(item));
        return builder.ToString().TrimEnd();
    }

    private static string BuildHandoffExcerpt(ContextItem item)
    {
        return string.Join(
            "\n",
            $"## Added excerpt ({DateTimeOffset.UtcNow:yyyy-MM-dd'T'HH:mm:ss'Z'})",
            string.Empty,
            $"### {item.Title}",
            $"- **Source**: {DescribeSource(item)}",
            string.IsNullOrWhiteSpace(item.Timestamp) ? string.Empty : $"- **Timestamp**: {item.Timestamp}",
            string.IsNullOrWhiteSpace(item.Url) ? string.Empty : $"- **Link**: {item.Url}",
            string.Empty,
            GetItemBody(item).Trim()).TrimEnd();
    }

    // Embedded results name their source and carry every extract, matching what a pin stores.
    private static string DescribeSource(ContextItem item)
    {
        return item.Source == ContextSource.SharePointEmbedded
            ? EmbeddedSnippetMetadata.GetSourceLabel(item)
            : item.Source.ToString();
    }

    private static string GetItemBody(ContextItem item)
    {
        return item.Source == ContextSource.SharePointEmbedded
            ? EmbeddedSnippetMetadata.BuildContextText(item)
            : item.Snippet;
    }

    private static async Task AppendMarkdownToFileAsync(string filePath, string content, CancellationToken cancellationToken)
    {
        var prefix = File.Exists(filePath) && new FileInfo(filePath).Length > 0 ? "\n\n" : string.Empty;
        using var stream = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.Read);
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        await writer.WriteAsync($"{prefix}{content.TrimEnd()}\n").ConfigureAwait(false);
        await writer.FlushAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static async Task WriteAllTextAsync(string filePath, string content, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var stream = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.Read);
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        await writer.WriteAsync(content).ConfigureAwait(false);
        await writer.FlushAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private async Task<HydrationResult> TryHydrateContextItemForHandoffAsync(ContextItem item, CancellationToken cancellationToken)
    {
        if (!CanHydrateForHandoff(item.Source))
        {
            return new HydrationResult(item, false);
        }

        try
        {
            var settings = await packageServices.GetSettingsSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var token = await authProvider.Value
                .GetAccessTokenAsync(settings.ToAuthSettings(), settings.ToFeatureOptions(), cancellationToken)
                .ConfigureAwait(false);
            var hydrated = await HydrateContextItemForHandoffAsync(token.AccessToken, item, cancellationToken).ConfigureAwait(false);
            return new HydrationResult(hydrated, false);
        }
        catch (GraphApiException ex)
        {
            logger.LogWarning($"Unable to hydrate '{item.Title}' for handoff content: {ex.Message}");
            return new HydrationResult(item, true);
        }
        catch (ContextRelayAuthenticationException ex)
        {
            logger.LogWarning($"Unable to hydrate '{item.Title}' because authentication is unavailable: {ex.Message}");
            return new HydrationResult(item, true);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning($"Unable to hydrate '{item.Title}' because the Graph download failed: {ex.Message}");
            return new HydrationResult(item, true);
        }
        catch (InvalidDataException ex)
        {
            logger.LogWarning($"Unable to hydrate '{item.Title}' because the downloaded content was invalid: {ex.Message}");
            return new HydrationResult(item, true);
        }
        catch (JsonException ex)
        {
            logger.LogWarning($"Unable to hydrate '{item.Title}' because the Graph response could not be parsed: {ex.Message}");
            return new HydrationResult(item, true);
        }
        catch (IOException ex)
        {
            logger.LogWarning($"Unable to hydrate '{item.Title}' because the content stream could not be read: {ex.Message}");
            return new HydrationResult(item, true);
        }
    }

    private async Task<ContextItem> HydrateContextItemForHandoffAsync(string accessToken, ContextItem item, CancellationToken cancellationToken)
    {
        return item.Source switch
        {
            ContextSource.Mail => await HydrateMailItemAsync(accessToken, item, cancellationToken).ConfigureAwait(false),
            ContextSource.SharePoint => await HydrateDriveItemAsync(accessToken, item, cancellationToken).ConfigureAwait(false),
            ContextSource.OneDrive => await HydrateDriveItemAsync(accessToken, item, cancellationToken).ConfigureAwait(false),
            ContextSource.OneNote => await HydrateOneNoteItemAsync(accessToken, item, cancellationToken).ConfigureAwait(false),
            _ => item
        };
    }

    private async Task<ContextItem> HydrateMailItemAsync(string accessToken, ContextItem item, CancellationToken cancellationToken)
    {
        if (!item.Metadata.TryGetValue("messageId", out var messageId) || string.IsNullOrWhiteSpace(messageId))
        {
            return item;
        }

        using var response = await graphClient
            .SendWithRetryAsync(
                $"{graphClient.BaseUrl}/v1.0/me/messages/{Uri.EscapeDataString(messageId)}?$select=body",
                accessToken,
                HttpMethod.Get,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var bodyEnvelope = await graphClient.ReadJsonAsync<MailBodyEnvelope>(response, cancellationToken).ConfigureAwait(false);
        var hydratedBody = NormalizeMailBody(bodyEnvelope.Body?.Content, bodyEnvelope.Body?.ContentType);
        return string.IsNullOrWhiteSpace(hydratedBody)
            ? item
            : CloneItemWithSnippet(item, hydratedBody);
    }

    private async Task<ContextItem> HydrateDriveItemAsync(string accessToken, ContextItem item, CancellationToken cancellationToken)
    {
        if (!item.Metadata.TryGetValue("driveId", out var driveId) ||
            string.IsNullOrWhiteSpace(driveId) ||
            !item.Metadata.TryGetValue("id", out var itemId) ||
            string.IsNullOrWhiteSpace(itemId))
        {
            return item;
        }

        item.Metadata.TryGetValue("mimeType", out var mimeType);
        var content = await DownloadDriveItemContentAsync(
            accessToken,
            driveId,
            itemId,
            InferDriveContentMode(item.Title, mimeType),
            cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(content)
            ? item
            : CloneItemWithSnippet(item, content);
    }

    private async Task<ContextItem> HydrateOneNoteItemAsync(string accessToken, ContextItem item, CancellationToken cancellationToken)
    {
        if (!item.Metadata.TryGetValue("pageId", out var pageId) || string.IsNullOrWhiteSpace(pageId))
        {
            return item;
        }

        var url = $"{graphClient.BaseUrl}/v1.0/me/onenote/pages/{Uri.EscapeDataString(pageId)}/content";
        using var response = await graphClient
            .SendWithRetryAsync(url, accessToken, HttpMethod.Get, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return item;
        }

        var html = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        var content = NormalizeHtmlToText(html);
        return string.IsNullOrWhiteSpace(content)
            ? item
            : CloneItemWithSnippet(item, content);
    }

    private async Task<string> DownloadDriveItemContentAsync(
        string accessToken,
        string driveId,
        string itemId,
        DriveContentMode mode,
        CancellationToken cancellationToken)
    {
        switch (mode)
        {
            case DriveContentMode.PlainText:
            {
                using var response = await SendDriveItemContentRequestAsync(accessToken, driveId, itemId, format: null, cancellationToken).ConfigureAwait(false);
                return NormalizeDownloadedText(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            }

            case DriveContentMode.HtmlConvertible:
            {
                using var response = await SendDriveItemContentRequestAsync(accessToken, driveId, itemId, format: "html", cancellationToken).ConfigureAwait(false);
                return NormalizeHtmlToText(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
            }

            case DriveContentMode.Docx:
            {
                using var response = await SendDriveItemContentRequestAsync(accessToken, driveId, itemId, format: null, cancellationToken).ConfigureAwait(false);
                using var responseStream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                using var buffer = new MemoryStream();
                await responseStream.CopyToAsync(buffer, 81920, cancellationToken).ConfigureAwait(false);
                buffer.Position = 0;
                return ExtractDocxText(buffer);
            }

            default:
                return string.Empty;
        }
    }

    private async Task<HttpResponseMessage> SendDriveItemContentRequestAsync(
        string accessToken,
        string driveId,
        string itemId,
        string? format,
        CancellationToken cancellationToken)
    {
        var suffix = string.IsNullOrWhiteSpace(format) ? string.Empty : $"?format={format}";
        var url = $"{graphClient.BaseUrl}/v1.0/drives/{Uri.EscapeDataString(driveId)}/items/{Uri.EscapeDataString(itemId)}/content{suffix}";
        var response = await graphClient
            .SendWithRetryAsync(url, accessToken, HttpMethod.Get, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            using (response)
            {
                JsonDocument? errorDocument = null;
                try
                {
                    var responseBody = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(responseBody))
                    {
                        errorDocument = JsonDocument.Parse(responseBody);
                    }
                }
                catch (JsonException)
                {
                }

                using (errorDocument)
                {
                    string? graphErrorCode = null;
                    string? graphErrorMessage = null;
                    if (errorDocument is not null &&
                        errorDocument.RootElement.ValueKind == JsonValueKind.Object &&
                        errorDocument.RootElement.TryGetProperty("error", out var errorElement) &&
                        errorElement.ValueKind == JsonValueKind.Object)
                    {
                        if (errorElement.TryGetProperty("code", out var codeElement) &&
                            codeElement.ValueKind == JsonValueKind.String)
                        {
                            graphErrorCode = codeElement.GetString();
                        }

                        if (errorElement.TryGetProperty("message", out var messageElement) &&
                            messageElement.ValueKind == JsonValueKind.String)
                        {
                            graphErrorMessage = messageElement.GetString();
                        }
                    }

                    var statusDescription = $"{(int)response.StatusCode} {response.ReasonPhrase}".Trim();
                    var message = $"The drive item content request did not complete successfully. URL: {url}. HTTP status: {statusDescription}.";
                    if (!string.IsNullOrWhiteSpace(graphErrorCode))
                    {
                        message += $" Graph error code: {graphErrorCode}.";
                    }

                    if (!string.IsNullOrWhiteSpace(graphErrorMessage))
                    {
                        message += $" Graph error message: {graphErrorMessage}.";
                    }

                    throw new InvalidOperationException(message);
                }
            }
        }

        return response;
    }

    private static bool CanHydrateForHandoff(ContextSource source)
    {
        return source == ContextSource.Mail ||
            source == ContextSource.SharePoint ||
            source == ContextSource.OneDrive ||
            source == ContextSource.OneNote;
    }

    private static ContextItem CloneItemWithSnippet(ContextItem item, string snippet)
    {
        var clone = CloneItem(item);
        clone.Snippet = snippet;
        return clone;
    }

    private static string NormalizeMailBody(string? content, string? contentType)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return string.Empty;
        }

        var body = content!;
        return string.Equals(contentType, "html", StringComparison.OrdinalIgnoreCase)
            ? NormalizeHtmlToText(body)
            : NormalizeDownloadedText(body);
    }

    private static string NormalizeDownloadedText(string value)
    {
        return value
            .Replace("\uFEFF", string.Empty)
            .Replace("\r\n", "\n")
            .Replace('\r', '\n')
            .Trim();
    }

    private static string NormalizeHtmlToText(string html)
    {
        var text = html
            .Replace("<br>", "\n")
            .Replace("<br/>", "\n")
            .Replace("<br />", "\n");
        text = Regex.Replace(text, "</p\\s*>", "\n\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, "<[^>]+>", string.Empty);
        text = WebUtility.HtmlDecode(text);
        text = NormalizeDownloadedText(text);
        return Regex.Replace(text, "\n{3,}", "\n\n");
    }

    private static string ExtractDocxText(Stream docxStream)
    {
        using var archive = new ZipArchive(docxStream, ZipArchiveMode.Read, leaveOpen: false);
        var entries = archive.Entries
            .Where(entry => entry.FullName.StartsWith("word/", StringComparison.OrdinalIgnoreCase) &&
                (entry.FullName.Equals("word/document.xml", StringComparison.OrdinalIgnoreCase) ||
                    Regex.IsMatch(entry.FullName, "^word/(header\\d+|footer\\d+|footnotes|endnotes)\\.xml$", RegexOptions.IgnoreCase)))
            .ToArray();
        var parts = new List<string>();
        foreach (var entry in entries)
        {
            using var entryStream = entry.Open();
            using var reader = new StreamReader(entryStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var xml = reader.ReadToEnd();
            var text = ExtractWordprocessingText(xml);
            if (!string.IsNullOrWhiteSpace(text))
            {
                parts.Add(text);
            }
        }

        return string.Join("\n\n", parts).Trim();
    }

    private static string ExtractWordprocessingText(string xml)
    {
        var text = xml
            .Replace("<w:tab/>", "\t")
            .Replace("<w:tab />", "\t");
        text = Regex.Replace(text, "<w:(?:br|cr)\\s*/>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, "</w:p>", "\n\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, "<[^>]+>", string.Empty);
        text = WebUtility.HtmlDecode(text);
        text = NormalizeDownloadedText(text);
        text = Regex.Replace(text, "[ \\t]+\n", "\n");
        text = Regex.Replace(text, "\n[ \\t]+", "\n");
        text = Regex.Replace(text, "\n{3,}", "\n\n");
        text = Regex.Replace(text, "[ \\t]{2,}", " ");
        return text.Trim();
    }

    private static DriveContentMode InferDriveContentMode(string name, string? mimeType)
    {
        var extension = Path.GetExtension(name ?? string.Empty).TrimStart('.').ToLowerInvariant();
        var normalizedMimeType = mimeType ?? string.Empty;
        if (extension == "docx" || extension == "dotx" || extension == "docm" || extension == "dotm")
        {
            return DriveContentMode.Docx;
        }

        if (extension == "eml" || extension == "msg")
        {
            return DriveContentMode.HtmlConvertible;
        }

        if (PlainTextExtensions.Contains(extension) ||
            (!string.IsNullOrWhiteSpace(normalizedMimeType) && normalizedMimeType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)) ||
            string.Equals(normalizedMimeType, "application/json", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalizedMimeType, "application/xml", StringComparison.OrdinalIgnoreCase))
        {
            return DriveContentMode.PlainText;
        }

        return DriveContentMode.Unsupported;
    }

    private static readonly HashSet<string> PlainTextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "txt", "md", "markdown", "json", "jsonl", "csv", "tsv", "log", "xml", "yaml", "yml",
        "html", "htm", "css", "js", "ts", "tsx", "jsx", "py", "java", "cs", "go", "rs", "sql"
    };

    private static string GetCacheFilePath(string workspaceRoot)
    {
        return Path.Combine(workspaceRoot, ".vs", "ContextRelay", "cache.json");
    }

    private static FileSelectionQueryUpdate MergeSelectedFilesIntoQuery(
        string currentQuery,
        IReadOnlyList<string> selectedFiles,
        IReadOnlyList<string> workspaceRoots)
    {
        var existingCandidates = FileMentionResolver.ExtractCandidates(currentQuery);
        var remainingCapacity = FileMentionResolver.MaxFileMentions - existingCandidates.Count;
        if (remainingCapacity <= 0)
        {
            return new FileSelectionQueryUpdate(
                currentQuery,
                ContextRelayLocalizedStrings.GetFilePickerMentionLimitReachedStatus(FileMentionResolver.MaxFileMentions));
        }

        var normalizedSelections = selectedFiles
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(Path.GetFullPath)
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var normalizedWorkspaceRoots = workspaceRoots
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(Path.GetFullPath)
            .Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (normalizedWorkspaceRoots.Length == 0 && normalizedSelections.Length > 0)
        {
            normalizedWorkspaceRoots = normalizedSelections
                .Select(path => WorkspaceRootInference.InferWorkspaceRootFromPath(path))
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => Path.GetFullPath(path!))
                .Where(Directory.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        if (normalizedWorkspaceRoots.Length == 0)
        {
            return new FileSelectionQueryUpdate(currentQuery, ContextRelayLocalizedStrings.FilePickerWorkspaceUnavailableStatus);
        }

        var existingMentionPaths = new HashSet<string>(
            existingCandidates.Select(candidate => NormalizeComparablePath(candidate.RawPath)),
            StringComparer.OrdinalIgnoreCase);

        var mentionTokens = new List<string>();
        var skippedCount = 0;
        foreach (var selectedPath in normalizedSelections)
        {
            if (mentionTokens.Count >= remainingCapacity)
            {
                skippedCount++;
                continue;
            }

            if (!CopilotSupportedFilePolicy.IsSupported(selectedPath))
            {
                skippedCount++;
                continue;
            }

            var workspaceRoot = normalizedWorkspaceRoots
                .Where(root => IsPathWithinRoot(selectedPath, root))
                .OrderByDescending(root => root.Length)
                .FirstOrDefault();
            if (workspaceRoot is null)
            {
                skippedCount++;
                continue;
            }

            var relativePath = GetRelativeWorkspacePath(workspaceRoot, selectedPath);
            var comparablePath = NormalizeComparablePath(relativePath);
            if (!existingMentionPaths.Add(comparablePath))
            {
                skippedCount++;
                continue;
            }

            mentionTokens.Add(BuildMentionToken(relativePath));
        }

        if (mentionTokens.Count == 0)
        {
            if (normalizedSelections.Length > 0 && existingCandidates.Count >= FileMentionResolver.MaxFileMentions)
            {
                return new FileSelectionQueryUpdate(
                    currentQuery,
                    ContextRelayLocalizedStrings.GetFilePickerMentionLimitReachedStatus(FileMentionResolver.MaxFileMentions));
            }

            return new FileSelectionQueryUpdate(currentQuery, ContextRelayLocalizedStrings.FilePickerNoWorkspaceFilesSelectedStatus);
        }

        var updatedQuery = AppendMentionTokens(currentQuery, mentionTokens);
        var status = skippedCount > 0
            ? ContextRelayLocalizedStrings.GetFilePickerFilesAddedPartialStatus(mentionTokens.Count, skippedCount)
            : ContextRelayLocalizedStrings.GetFilePickerFilesAddedStatus(mentionTokens.Count);
        return new FileSelectionQueryUpdate(updatedQuery, status);
    }

    private static bool IsPathWithinRoot(string path, string root)
    {
        var normalizedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normalizedPath = Path.GetFullPath(path);
        if (string.Equals(normalizedPath, normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var rootWithSeparator = normalizedRoot + Path.DirectorySeparatorChar;
        return normalizedPath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase);
    }

    private static string GetRelativeWorkspacePath(string workspaceRoot, string absolutePath)
    {
        var normalizedRoot = workspaceRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rootWithSeparator = normalizedRoot + Path.DirectorySeparatorChar;
        var relative = absolutePath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase)
            ? absolutePath.Substring(rootWithSeparator.Length)
            : Path.GetFileName(absolutePath);
        return relative.Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/');
    }

    private static string BuildMentionToken(string relativePath)
    {
        var normalizedPath = relativePath.Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/');
        var requiresQuotes = normalizedPath.IndexOfAny(new[] { ' ', '\t', '\r', '\n', '#' }) >= 0;
        return requiresQuotes
            ? $"#\"{normalizedPath}\""
            : $"#{normalizedPath}";
    }

    private static string AppendMentionTokens(string currentQuery, IReadOnlyList<string> mentionTokens)
    {
        var separator = string.IsNullOrWhiteSpace(currentQuery) || char.IsWhiteSpace(currentQuery[currentQuery.Length - 1])
            ? string.Empty
            : " ";
        return string.IsNullOrWhiteSpace(currentQuery)
            ? string.Join(" ", mentionTokens)
            : currentQuery + separator + string.Join(" ", mentionTokens);
    }

    private static string NormalizeComparablePath(string path)
    {
        return (path ?? string.Empty)
            .Trim()
            .Replace(Path.DirectorySeparatorChar, '/')
            .Replace(Path.AltDirectorySeparatorChar, '/');
    }

    private void OnSharedStoreChanged(object? sender, SharedStoreChangedEventArgs e)
    {
        if (e.FileKind != SharedStoreFileKind.ChatHistory &&
            e.FileKind != SharedStoreFileKind.Snippets &&
            e.FileKind != SharedStoreFileKind.HandoffIndex)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await RefreshStateAsync(state.StatusMessage, state.IsStatusError).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning($"Failed to refresh state after shared-store update: {ex.Message}");
            }
        });
    }

    private sealed class CacheSnapshotFile
    {
        public TtlLruCacheSnapshotEntry<string, ContextItem[]>[] Entries { get; set; } = Array.Empty<TtlLruCacheSnapshotEntry<string, ContextItem[]>>();
    }

    private sealed class MailBodyEnvelope
    {
        public MailBodyContent? Body { get; set; }
    }

    private sealed class MailBodyContent
    {
        public string? ContentType { get; set; }

        public string? Content { get; set; }
    }

    private sealed class HydrationResult
    {
        public HydrationResult(ContextItem item, bool fellBackToExcerpt)
        {
            Item = item;
            FellBackToExcerpt = fellBackToExcerpt;
        }

        public ContextItem Item { get; }

        public bool FellBackToExcerpt { get; }
    }

    private sealed class FilePromptContext
    {
        public FilePromptContext(string prompt, IReadOnlyList<ResolvedFileMention> files)
        {
            Prompt = prompt;
            Files = files;
        }

        public string Prompt { get; }

        public IReadOnlyList<ResolvedFileMention> Files { get; }
    }

    private sealed class FileSelectionQueryUpdate
    {
        public FileSelectionQueryUpdate(string queryText, string statusMessage)
        {
            QueryText = queryText;
            StatusMessage = statusMessage;
        }

        public string QueryText { get; }

        public string StatusMessage { get; }
    }

    private enum DriveContentMode
    {
        PlainText,
        Docx,
        HtmlConvertible,
        Unsupported
    }
}
