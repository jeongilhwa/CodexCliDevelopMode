using CodexDesk.Accounts;
using CodexDesk.Diagnostics;
using CodexDesk.Services;
using CodexDesk.AppServer;
using InterceptKit.Core;
using InterceptKit.Presentation;
using InterceptKit.WebView;
using InterceptKit.WebView.Windows;
using Microsoft.Extensions.Logging;

namespace CodexDesk;

public static class MauiProgram
{
	public static MauiApp CreateMauiApp()
	{
		var builder = MauiApp.CreateBuilder();
		builder
			.UseMauiApp<App>()
			.ConfigureFonts(fonts =>
			{
				fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
			});
		builder.Logging.AddProvider(new AppFileLoggerProvider(AppDiagnostics.LogDirectory));

		builder.Services.AddSingleton<CodexDesk.Services.CodexInteractiveChatService>();
		builder.Services.AddSingleton<CodexDesk.AppServer.ICodexAppServerProcessStartInfoFactory, CodexDesk.AppServer.CodexAppServerProcessStartInfoFactory>();
		builder.Services.AddSingleton<CodexDesk.AppServer.ICodexAppServerClient, CodexDesk.AppServer.CodexAppServerClient>();
		builder.Services.AddSingleton<CodexDesk.Services.RoslynFeatureCompiler>();
		builder.Services.AddSingleton<CodexDesk.Services.RoslynDraftStore>();
		builder.Services.AddChatProvider("app-server", "App Server", "codex",
			sp => ActivatorUtilities.CreateInstance<CodexAppServerChatService>(sp),
			usesCodexCliPath: true, supportsAppTools: true, supportsCodexCliResume: true);
		builder.Services.AddSingleton(_ => new CodexAcpClient());
		builder.Services.AddChatProvider("codex-acp", "Codex ACP", "codex-acp",
			sp => new CodexAppServerChatService(sp.GetRequiredService<CodexAcpClient>()));
		builder.Services.AddSingleton<IPreferences>(_ => Preferences.Default);
		builder.Services.AddSingleton<CodexChatModes>();
		builder.Services.AddSingleton<CodexDesk.Services.CodexPromptMacroService>();
		builder.Services.AddSingleton<CodexDesk.Services.BrowserStateService>();
		builder.Services.AddSingleton<CodexDesk.Services.BrowserAutomationService>();
		builder.Services.AddSingleton<CodexDesk.Services.IBrowserAutomationService>(static services => services.GetRequiredService<CodexDesk.Services.BrowserAutomationService>());
		builder.Services.AddSingleton<CodexDesk.Services.NetworkCaptureStateService>();
		builder.Services.AddSingleton<CodexDesk.Services.WorkspaceNavigationService>();
		builder.Services.AddSingleton<CodexDesk.Services.WorkspaceMenu>();
		builder.Services.AddSingleton<IInterceptSessionStore, InterceptSessionStore>();
		builder.Services.AddSingleton<WebViewInterceptRuntimeState>();
		builder.Services.AddSingleton<WebView2InterceptAdapter>();
		builder.Services.AddSingleton<IWebViewInterceptPlatformAdapter>(static services => services.GetRequiredService<WebView2InterceptAdapter>());
		builder.Services.AddSingleton<WebView2InterceptController>();
		builder.Services.AddSingleton<IInterceptDecisionSink>(static services => services.GetRequiredService<WebView2InterceptController>());
		builder.Services.AddSingleton<InterceptWorkspaceService>();
		builder.Services.AddSingleton<WebViewInterceptPanelState>();
		builder.Services.AddSingleton(_ => new LocalAccountStore(Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexDesk", "Accounts")));
		builder.Services.AddSingleton(_ => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }));
		builder.Services.AddSingleton(services => new GoogleSignIn(
			services.GetRequiredService<HttpClient>(),
			uri => MainThread.InvokeOnMainThreadAsync(() => Launcher.Default.OpenAsync(uri)),
			Environment.GetEnvironmentVariable("CODEXDESK_GOOGLE_CLIENT_ID"),
			Environment.GetEnvironmentVariable("CODEXDESK_GOOGLE_CLIENT_SECRET")));
		builder.Services.AddSingleton<ISecureStorage>(_ => SecureStorage.Default);
		builder.Services.AddSingleton<AccountSession>();
		builder.Services.AddSingleton<MainPage>();
		builder.Services.AddMauiBlazorWebView();

#if DEBUG
		builder.Services.AddBlazorWebViewDeveloperTools();
		builder.Logging.AddDebug();
#endif

		var app = builder.Build();
		AppDiagnostics.Initialize(app.Services.GetRequiredService<ILoggerFactory>());
		return app;
	}
}
