using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ContextRelay.Core.Adapters;
using ContextRelay.Core.Auth;
using ContextRelay.Core.Cache;
using ContextRelay.Core.Chat;
using ContextRelay.Core.Embedded;
using ContextRelay.Core.FileContext;
using ContextRelay.Core.Models;
using ContextRelay.Core.Router;
using ContextRelay.Core.Settings;
using ContextRelay.Core.SharedStore;
using ContextRelay.Core.Snippets;
using Xunit;

namespace ContextRelay.Core.Tests.ToolWindows;

[Collection(ContextRelayLocalizedStringsStateCollection.Name)]
public sealed class EmbeddedHostLifecycleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopDuringAuthentication_DoesNotRetrieveEvenWhenProviderIgnoresCancellation(bool honorCancellation)
    {
        using var fixture = new HostFixture();
        fixture.Auth.HonorCancellation = honorCancellation;
        var pending = fixture.SearchAsync(TestContext.Current.CancellationToken);
        await fixture.Auth.Started.Task.WaitAsync(TestContext.Current.CancellationToken);

        fixture.Invoke("StopGeneration");
        Assert.True(fixture.Auth.RequestToken.IsCancellationRequested);
        fixture.Auth.Release.TrySetResult(true);
        var result = await pending;

        Assert.Equal(0, fixture.Handler.CallCount);
        Assert.Null(fixture.GetField("activeEmbeddedRequestCancellation"));
        var status = Assert.IsType<string>(result.GetType().GetProperty("StatusMessage")!.GetValue(result));
        Assert.Contains("stopp", status, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Authentication_PropagatesCallerAndDisposalCancellation(bool disposing)
    {
        using var fixture = new HostFixture();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var pending = fixture.SearchAsync(caller.Token);
        await fixture.Auth.Started.Task.WaitAsync(TestContext.Current.CancellationToken);

        if (disposing)
        {
            fixture.Disposal.Cancel();
        }
        else
        {
            caller.Cancel();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(0, fixture.Handler.CallCount);
        Assert.Null(fixture.GetField("activeEmbeddedRequestCancellation"));
    }

    [Fact]
    public async Task InitialStateRefresh_DoesNotStartAuthenticationBeforeDeferredLookup()
    {
        using var fixture = new HostFixture();

        await fixture.InvokeAsync("GetStateAsync");

        Assert.False(((Lazy<IContextRelayAuthProvider>)fixture.GetField("authProvider")!).IsValueCreated);
    }

    [Fact]
    public async Task AccountRefresh_SignOutClearsResultsAndCacheBeforeSameAccountSignsInAgain()
    {
        using var fixture = new HostFixture();
        // Existing results belong to a session whose auth provider has already been initialized.
        _ = ((Lazy<IContextRelayAuthProvider>)fixture.GetField("authProvider")!).Value;
        fixture.Service.ObserveAccount("account-1");
        var first = await fixture.Service.SearchAsync(fixture.CreateRequest(), TestContext.Current.CancellationToken);
        fixture.SetField("currentSearchResults", new[] { first.Items[0], new ContextItem { Source = ContextSource.Mail, Title = "mail" } });
        fixture.SetField("lastSearchRoute", SlashCommandRouter.Parse("/embedded renewal"));
        fixture.SetField("lastSearchSummary", "old Embedded summary");
        fixture.Auth.Account = null;

        var state = await fixture.InvokeAsync("GetStateAsync");

        Assert.Equal(0, fixture.Service.CachedEntryCount);
        Assert.Null(state.GetType().GetProperty("SignedInUser")!.GetValue(state));
        var results = Assert.IsAssignableFrom<IReadOnlyList<ContextItem>>(state.GetType().GetProperty("SearchResults")!.GetValue(state));
        Assert.Equal(ContextSource.Mail, Assert.Single(results).Source);
        Assert.Equal(string.Empty, state.GetType().GetProperty("SearchSummary")!.GetValue(state));

        fixture.Auth.Account = new ContextRelayAccountInfo { HomeAccountId = "account-1", Username = "user" };
        await fixture.InvokeAsync("GetStateAsync");
        var next = await fixture.Service.SearchAsync(fixture.CreateRequest(), TestContext.Current.CancellationToken);
        Assert.False(next.FromCache);
        Assert.Equal(2, fixture.Handler.CallCount);
    }

    [Fact]
    public async Task StopBeforeTheRequestStarts_NeverAsksForAToken()
    {
        using var fixture = new HostFixture();
        // Authentication never blocks here, so a lost Stop fails the assertions instead of hanging.
        fixture.Auth.Release.TrySetResult(true);
        Task<object>? pending = null;
        await fixture.WithGateHeldAsync(() =>
        {
            pending = fixture.SubmitAsync("/embedded renewal");
            Assert.False(pending.IsCompleted);
            fixture.Invoke("StopGeneration");
            return Task.CompletedTask;
        });
        Assert.NotNull(pending);
        var state = await pending.WaitAsync(TestContext.Current.CancellationToken);

        Assert.False(fixture.Auth.Started.Task.IsCompleted);
        Assert.Equal(0, fixture.Handler.CallCount);
        Assert.Contains("stopp", Status(state), StringComparison.OrdinalIgnoreCase);

        // The earlier Stop must not cancel the next submission.
        Assert.Single(Results(await fixture.SubmitAsync("/embedded renewal")));
    }

    [Fact]
    public async Task StopAfterViewModelExposesStop_CancelsBeforeHostSubmissionAndDoesNotAffectNext()
    {
        using var fixture = new HostFixture();
        fixture.Auth.Release.TrySetResult(true);
        using var viewModel = fixture.CreateComposer();
        var viewModelType = viewModel.GetType();
        viewModelType.GetField("queryText", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(viewModel, "/embedded renewal");

        var command = viewModelType.GetProperty("SearchCommand")!.GetValue(viewModel)!;
        var execute = command.GetType().GetMethods()
            .Single(method => method.Name == "ExecuteAsync" && method.GetParameters().Length == 3);
        var primaryText = viewModelType.GetProperty("PrimaryActionButtonText")!;
        var stopText = Assert.IsType<string>(viewModelType.GetProperty("StopGenerationButtonText")!.GetValue(viewModel));
        var searchText = Assert.IsType<string>(viewModelType.GetProperty("SearchButtonText")!.GetValue(viewModel));
        Assert.False(string.IsNullOrWhiteSpace(stopText));
        Assert.NotEqual(searchText, stopText);
        var stopIssued = false;
        var notifyPropertyChanged = Assert.IsAssignableFrom<INotifyPropertyChanged>(viewModel);
        notifyPropertyChanged.PropertyChanged += (_, args) =>
        {
            if (!stopIssued && args.PropertyName == "PrimaryActionButtonText" && Equals(primaryText.GetValue(viewModel), stopText))
            {
                stopIssued = true;
                var stop = (Task)execute.Invoke(command, new object?[] { null, null, TestContext.Current.CancellationToken })!;
                Assert.True(stop.IsCompletedSuccessfully);
            }
        };

        var submission = (Task)execute.Invoke(command, new object?[] { null, null, TestContext.Current.CancellationToken })!;
        await submission.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.True(stopIssued);
        Assert.False(fixture.Auth.Started.Task.IsCompleted);
        Assert.Equal(0, fixture.Handler.CallCount);
        Assert.Contains("stopp", Status(fixture.GetField("state")!), StringComparison.OrdinalIgnoreCase);

        // The captured Stop epoch is per submission, so the prior Stop does not block the next request.
        var nextSubmission = (Task)execute.Invoke(command, new object?[] { null, null, TestContext.Current.CancellationToken })!;
        await nextSubmission.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.True(fixture.Auth.Started.Task.IsCompleted);
        Assert.Equal(1, fixture.Handler.CallCount);
    }

    [Fact]
    public async Task ConsentFailure_ShowsGuidanceAndOtherSourcesKeepWorking()
    {
        using var fixture = new HostFixture();
        fixture.Auth.EmbeddedFailure = new ContextRelayAuthenticationException(
            ContextRelayAuthenticationErrorCode.EmbeddedConsentRequired,
            "AADSTS65001 sample consent failure");

        var embedded = await fixture.SubmitAsync("/embedded renewal");

        var status = Status(embedded);
        Assert.Contains("FileStorageContainer.Selected", status, StringComparison.Ordinal);
        Assert.Contains("AADSTS65001 sample consent failure", status, StringComparison.Ordinal);
        Assert.Equal(0, fixture.Handler.CallCount);

        var mail = await fixture.SubmitAsync("/mail renewal");

        Assert.Equal(ContextSource.Mail, Assert.Single(Results(mail)).Source);
        Assert.Equal(1, fixture.Mail.CallCount);
    }

    [Fact]
    public async Task SettingsChange_DropsCachedEmbeddedResponses()
    {
        using var fixture = new HostFixture();
        fixture.Auth.Release.TrySetResult(true);
        await fixture.SubmitAsync("/embedded renewal");
        await fixture.SubmitAsync("/embedded renewal");
        Assert.Equal(1, fixture.Handler.CallCount);

        fixture.Settings.EmbeddedSources[0].Name = "Renamed";
        var state = await fixture.SubmitAsync("/embedded renewal");

        Assert.Equal(2, fixture.Handler.CallCount);
        Assert.Equal(ContextSource.SharePointEmbedded, Assert.Single(Results(state)).Source);
    }

    [Fact]
    public async Task CloudChange_DropsCachedAndDisplayedEmbeddedResponses()
    {
        using var fixture = new HostFixture();
        fixture.Auth.Release.TrySetResult(true);
        await fixture.SubmitAsync("/embedded renewal");
        Assert.Equal(1, fixture.Service.CachedEntryCount);

        fixture.Settings.CloudEnvironment = CloudEnvironment.USGovGCCHigh;
        var state = await fixture.SubmitAsync("/embedded renewal");

        Assert.Equal(0, fixture.Service.CachedEntryCount);
        Assert.Empty(Results(state));
        Assert.Equal(1, fixture.Handler.CallCount);
    }

    [Fact]
    public async Task SettingsChange_DropsAnEmptyEmbeddedSearchAndItsSummary()
    {
        using var fixture = new HostFixture();
        fixture.Handler.ReturnEmpty = true;
        fixture.Auth.Release.TrySetResult(true);

        var searched = await fixture.SubmitAsync("/embedded renewal");

        Assert.Empty(Results(searched));
        Assert.NotNull(fixture.GetField("lastSearchRoute"));
        var previousSummary = Assert.IsType<string>(searched.GetType().GetProperty("SearchSummary")!.GetValue(searched));
        Assert.Contains("No sources returned results", previousSummary, StringComparison.Ordinal);

        await (Task)fixture.Invoke("RemoveEmbeddedResultsAsync", "discarded")!;
        var state = fixture.GetField("state")!;

        Assert.Null(fixture.GetField("lastSearchRoute"));
        Assert.Null(fixture.GetField("lastSearchSummary"));
        Assert.Equal(string.Empty, state.GetType().GetProperty("SearchSummary")!.GetValue(state));
        Assert.Equal("discarded", Status(state));
    }

    [Fact]
    public async Task ClearCacheWhileInFlight_DiscardsTheLateResponse()
    {
        using var fixture = new HostFixture();
        fixture.Auth.Release.TrySetResult(true);
        fixture.Handler.Hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = fixture.SubmitAsync("/embedded renewal");
        await fixture.Handler.Started.Task.WaitAsync(TestContext.Current.CancellationToken);

        // ClearCacheAsync invalidates before it waits for the gate the pending request holds.
        var clear = fixture.InvokeAsync("ClearCacheAsync", TestContext.Current.CancellationToken);
        fixture.Handler.Hold.TrySetResult(true);
        var searched = await pending;
        await clear;

        Assert.Empty(Results(searched));
        Assert.Contains("discard", Status(searched), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, fixture.Service.CachedEntryCount);
    }

    [Fact]
    public async Task ClearCacheDuringAuthentication_DoesNotStartRetrievalAfterAuthentication()
    {
        using var fixture = new HostFixture();
        var pending = fixture.SubmitAsync("/embedded renewal");
        await fixture.Auth.Started.Task.WaitAsync(TestContext.Current.CancellationToken);

        var clear = fixture.InvokeAsync("ClearCacheAsync", TestContext.Current.CancellationToken);
        fixture.Auth.Release.TrySetResult(true);
        var searched = await pending;
        await clear;

        Assert.Empty(Results(searched));
        Assert.Contains("discard", Status(searched), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, fixture.Handler.CallCount);
        Assert.Equal(0, fixture.Service.CachedEntryCount);
    }

    [Fact]
    public async Task SettingsInvalidatedDuringAuthentication_DoesNotStartRetrievalAfterAuthentication()
    {
        using var fixture = new HostFixture();
        Assert.False((bool)fixture.Invoke("ObserveEmbeddedSettings", fixture.Settings)!);
        var pending = fixture.SubmitAsync("/embedded renewal");
        await fixture.Auth.Started.Task.WaitAsync(TestContext.Current.CancellationToken);

        fixture.Settings.EmbeddedSources[0].Name = "Renamed";
        Assert.True((bool)fixture.Invoke("ObserveEmbeddedSettings", fixture.Settings)!);
        fixture.Auth.Release.TrySetResult(true);
        var searched = await pending;

        Assert.Empty(Results(searched));
        Assert.Contains("discard", Status(searched), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, fixture.Handler.CallCount);
        Assert.Equal(0, fixture.Service.CachedEntryCount);
    }

    [Fact]
    public async Task WorkspaceSnapshot_NeverContainsEmbeddedResponses()
    {
        using var fixture = new HostFixture();
        fixture.Settings.PersistWorkspaceState = true;
        fixture.EnableWorkspace();
        fixture.Auth.Release.TrySetResult(true);

        // The first shared-source search creates the workspace cache; /embedded runs while it exists.
        await fixture.SubmitAsync("/mail first");
        var embedded = await fixture.SubmitAsync("/embedded renewal");
        Assert.Equal(ContextSource.SharePointEmbedded, Assert.Single(Results(embedded)).Source);
        Assert.Equal(1, fixture.Service.CachedEntryCount);
        await fixture.SubmitAsync("/mail second");

        var snapshot = await File.ReadAllTextAsync(fixture.SnapshotPath, TestContext.Current.CancellationToken);
        Assert.Contains("mail-only-title", snapshot, StringComparison.Ordinal);
        Assert.DoesNotContain("embedded-only-extract", snapshot, StringComparison.Ordinal);
        // Neither a cache key nor item metadata may carry the container type.
        Assert.DoesNotContain(fixture.Settings.EmbeddedSources[0].ContainerTypeId, snapshot, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SelectingSecondSourceFromComposer_EnablesRetrievalWithoutSubmittingOnSelection()
    {
        using var fixture = new HostFixture();
        const string SecondId = "22222222-3333-4444-5555-666666666666";
        fixture.Settings.EmbeddedSources.Add(new EmbeddedSourceSettings
        {
            Name = "Finance", ContainerTypeId = SecondId, Enabled = true
        });
        var state = fixture.GetField("state")!;
        var stateType = state.GetType();
        stateType.GetProperty("IsEmbeddedActive")!.SetValue(state, true);
        stateType.GetProperty("EmbeddedSources")!.SetValue(state, fixture.Settings.EmbeddedSources.ToArray());
        using var composer = fixture.CreateComposer();
        var type = composer.GetType();
        type.GetMethod("ApplyState", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(composer, new[] { state });
        type.GetProperty("QueryText")!.SetValue(composer, "/embedded renewal");
        Assert.True((bool)type.GetProperty("IsEmbeddedSourceSelectorOpen")!.GetValue(composer)!);

        var rows = (object[])type.GetProperty("EmbeddedSourceOptions")!.GetValue(composer)!;
        var command = rows[1].GetType().GetProperty("SelectCommand")!.GetValue(rows[1])!;
        var execute = Array.Find(command.GetType().GetMethods(),
            method => method.Name == "ExecuteAsync" && method.GetParameters().Length == 3)!;
        await (Task)execute.Invoke(command, new object?[] { null, null, TestContext.Current.CancellationToken })!;
        Assert.Equal(SecondId, fixture.GetField("selectedEmbeddedContainerTypeId"));
        Assert.False(fixture.Auth.Started.Task.IsCompleted);

        fixture.Auth.Release.TrySetResult(true);
        Assert.Single(Results(await fixture.SubmitAsync("/embedded renewal")));
        Assert.Equal(1, fixture.Handler.CallCount);
    }

    private static string Status(object state) => Assert.IsType<string>(state.GetType().GetProperty("StatusMessage")!.GetValue(state));

    private static IReadOnlyList<ContextItem> Results(object state) =>
        Assert.IsAssignableFrom<IReadOnlyList<ContextItem>>(state.GetType().GetProperty("SearchResults")!.GetValue(state));

    private sealed class HostFixture : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "ContextRelay-EmbeddedHost-" + Guid.NewGuid().ToString("N"));
        private readonly Type hostType;
        private readonly object host;
        private readonly Type stringsType;
        private readonly object originalLanguage;
        private readonly HttpClient http;
        private readonly ReflectedHostGate gate;
        private readonly ChatRequestStateMachine chat = new();

        public HostFixture()
        {
            var assembly = Assembly.LoadFrom(BuiltExtensionArtifactLocator.ResolveExtensionArtifactPath("ContextRelay.VSExtension.dll"));
            hostType = assembly.GetType("ContextRelay.VSExtension.Services.ContextRelayHost", true)!;
            host = RuntimeHelpers.GetUninitializedObject(hostType);
            gate = ReflectedHostGate.Create(hostType);
            var packageType = assembly.GetType("ContextRelay.VSExtension.Services.IContextRelayPackageServices", true)!;
            var package = DispatchProxy.Create(packageType, typeof(PackageProxy));
            Package = (PackageProxy)package;
            var settings = Package.Settings;
            settings.ClientId = "11111111-2222-3333-4444-555555555555";
            settings.EmbeddedEnabled = true;
            settings.EmbeddedSources.Add(new EmbeddedSourceSettings { Name = "Sample", ContainerTypeId = "11111111-2222-3333-4444-555555555555", Enabled = true });
            stringsType = assembly.GetType("ContextRelay.VSExtension.ToolWindows.ContextRelayLocalizedStrings", true)!;
            originalLanguage = stringsType.GetProperty("CurrentUiLanguage")!.GetValue(null)!;
            stringsType.GetMethod("SetUiLanguage")!.Invoke(null, new object[] { "en" });
            settings.UiLanguage = "en";
            http = new HttpClient(Handler);
            var graph = new GraphHttpClient(http);
            Service = new EmbeddedSearchService(new EmbeddedRetrievalAdapter(new RetrievalClient(graph)));
            var store = new FileSystemSharedSessionStore(new SharedStoreOptions { RootDirectory = root });
            SetField("packageServices", package);
            SetField("logger", RuntimeHelpers.GetUninitializedObject(assembly.GetType("ContextRelay.VSExtension.Services.ContextRelayOutputLogger", true)!));
            SetField("authProvider", new Lazy<IContextRelayAuthProvider>(() => Auth));
            SetField("graphClient", graph);
            SetField("embeddedSearchService", Service);
            SetField("sharedStore", store);
            SetField("snippetRepository", new SharedSnippetRepository(store));
            SetField("state", Activator.CreateInstance(assembly.GetType("ContextRelay.VSExtension.Services.ContextRelayHostState", true)!, true)!);
            SetField("gate", gate.Value);
            SetField("disposeCancellation", Disposal);
            SetField("activeChatRequestSync", new object());
            SetField("chatRequestStateMachine", chat);
            SetField("draftQuerySync", new object());
            SetField("draftQueryText", string.Empty);
            SetField("pendingAttachmentsSync", new object());
            SetField("pendingAttachments", new List<ResolvedAttachment>());
            SetField("currentSearchResults", Array.Empty<ContextItem>());
            SetField("searchCache", new TtlLruCache<string, ContextItem[]>());
            SetField("adapters", new Dictionary<ContextSource, IContextSearchAdapter> { [ContextSource.Mail] = Mail });
        }

        public TestAuth Auth { get; } = new();
        public CountingHandler Handler { get; } = new();
        public StubMailAdapter Mail { get; } = new();
        public EmbeddedSearchService Service { get; }
        public CancellationTokenSource Disposal { get; } = new();
        public PackageProxy Package { get; }
        public ContextRelaySettingsSnapshot Settings => Package.Settings;
        public string SnapshotPath => Path.Combine(root, "workspace", ".vs", "ContextRelay", "cache.json");

        public void EnableWorkspace() => Package.SolutionRoot = Path.Combine(root, "workspace");

        public IDisposable CreateComposer() => (IDisposable)Activator.CreateInstance(
            hostType.Assembly.GetType("ContextRelay.VSExtension.ToolWindows.ContextRelayWindowViewModel", true)!,
            new[] { host })!;

        public Task<object> SubmitAsync(string input) =>
            InvokeAsync("SubmitQueryAsync", input, null!, TestContext.Current.CancellationToken);

        public Task WithGateHeldAsync(Func<Task> action) => gate.ExecuteAsync(action, TestContext.Current.CancellationToken);

        public Task<object> SearchAsync(CancellationToken token) => InvokeAsync(
            "HandleEmbeddedCommandAsync", "/embedded renewal", SlashCommandRouter.Parse("/embedded renewal"),
            Assert.IsType<int>(GetField("stopRequestCount")), token);

        public object? GetField(string name) => hostType.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(host);
        public void SetField(string name, object value) => hostType.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(host, value);
        public object? Invoke(string name, params object[] args) => hostType.GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.Invoke(host, args);

        public async Task<object> InvokeAsync(string name, params object[] args)
        {
            var task = (Task)Invoke(name, args)!;
            await task;
            return task.GetType().GetProperty("Result")!.GetValue(task)!;
        }

        public EmbeddedSearchRequest CreateRequest() => new()
        {
            AccessToken = "test-token", AccountKey = "account-1", EndpointKey = "global",
            Source = new EmbeddedSourceSettings { Name = "Sample", ContainerTypeId = "11111111-2222-3333-4444-555555555555" },
            Query = "renewal", MaxResults = 10
        };

        public void Dispose()
        {
            stringsType.GetMethod("SetUiLanguage")!.Invoke(null, new[] { originalLanguage });
            chat.Dispose();
            gate.Dispose();
            Disposal.Dispose();
            http.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    public class PackageProxy : DispatchProxy
    {
        public ContextRelaySettingsSnapshot Settings { get; } = new();

        public string? SolutionRoot { get; set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            "GetSettingsSnapshotAsync" => Task.FromResult(Settings),
            "GetSolutionRootAsync" => Task.FromResult(SolutionRoot),
            "GetWorkspaceFilesAsync" => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>()),
            _ => throw new NotSupportedException(method.Name)
        };
    }

    private sealed class TestAuth : IContextRelayAuthProvider
    {
        public bool HonorCancellation { get; set; } = true;
        public ContextRelayAccountInfo? Account { get; set; } = new() { HomeAccountId = "account-1", Username = "user" };
        public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken RequestToken { get; private set; }
        public IReadOnlyList<string> GetRequiredScopes(ContextRelayFeatureOptions options) => Array.Empty<string>();
        public Task<ContextRelayAccountInfo?> GetAccountAsync(ContextRelayAuthSettings settings, CancellationToken cancellationToken = default) => Task.FromResult(Account);
        public Task<ContextRelayAccessToken?> TryGetAccessTokenSilentAsync(ContextRelayAuthSettings settings, ContextRelayFeatureOptions options, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ContextRelayAccessToken> GetAccessTokenAsync(ContextRelayAuthSettings settings, ContextRelayFeatureOptions options, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ContextRelayAccessToken { AccessToken = "shared-token", Account = Account });
        public Task<ContextRelayAccessToken> GetWorkIqAccessTokenAsync(ContextRelayAuthSettings settings, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ContextRelayAuthenticationException? EmbeddedFailure { get; set; }

        public async Task<ContextRelayAccessToken> GetEmbeddedAccessTokenAsync(ContextRelayAuthSettings settings, CancellationToken cancellationToken = default)
        {
            if (EmbeddedFailure is not null) throw EmbeddedFailure;
            RequestToken = cancellationToken;
            Started.TrySetResult(true);
            if (HonorCancellation) await Release.Task.WaitAsync(cancellationToken);
            else await Release.Task;
            return new ContextRelayAccessToken { AccessToken = "test-token", Account = Account };
        }
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int CallCount { get; private set; }
        public bool ReturnEmpty { get; set; }
        public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool>? Hold { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            Started.TrySetResult(true);
            if (Hold is not null) await Hold.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    ReturnEmpty
                        ? "{\"retrievalHits\":[]}"
                        : "{\"retrievalHits\":[{\"webUrl\":\"https://example.test/document\",\"extracts\":[{\"text\":\"embedded-only-extract\"}],\"resourceMetadata\":{\"title\":\"sample\"}}]}",
                    Encoding.UTF8,
                    "application/json")
            };
        }
    }

    private sealed class StubMailAdapter : IContextSearchAdapter
    {
        public int CallCount { get; private set; }
        public ContextSource Source => ContextSource.Mail;

        public Task<IReadOnlyList<ContextItem>> SearchAsync(string accessToken, string query, int maxResults, CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult<IReadOnlyList<ContextItem>>(new[] { new ContextItem { Source = ContextSource.Mail, Title = "mail-only-title" } });
        }
    }
}
