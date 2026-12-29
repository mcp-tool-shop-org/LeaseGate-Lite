using System.Diagnostics;
using LeaseGateLite.Contracts;
using Microsoft.Extensions.Logging;

namespace LeaseGateLite.App;

public static class MauiProgram
{
	public static MauiApp CreateMauiApp()
	{
		HookCrashLogging();
		var builder = MauiApp.CreateBuilder();
		builder
			.UseMauiApp<App>()
			.ConfigureFonts(fonts =>
			{
				fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
				fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
			});

		builder.Services.AddTransient<MainPage>();
		builder.Services.AddSingleton<DaemonAuthTokenLoader>();
		builder.Services.AddTransient<DaemonAuthHandler>();
		builder.Services.AddHttpClient<DaemonApiClient>(client =>
		{
			client.BaseAddress = new Uri("http://localhost:5177");
			client.Timeout = TimeSpan.FromSeconds(5);
			client.DefaultRequestHeaders.Add("X-Client-AppId", "LeaseGateLite.App");
			client.DefaultRequestHeaders.Add("X-Process-Name", Process.GetCurrentProcess().ProcessName);
		})
		.AddHttpMessageHandler<DaemonAuthHandler>();

#if DEBUG
		builder.Logging.AddDebug();
#endif

		return builder.Build();
	}

	private static void HookCrashLogging()
	{
		var crashLogWriter = new CrashLogWriter();
		crashLogWriter.EnsureSecureDirectory();

		var enableFirstChance =
#if DEBUG
			true;
#else
			string.Equals(
				Environment.GetEnvironmentVariable("LEASEGATE_ENABLE_FIRST_CHANCE_LOG"),
				"1",
				StringComparison.Ordinal);
#endif

		if (enableFirstChance)
		{
			AppDomain.CurrentDomain.FirstChanceException += (s, e) =>
			{
				crashLogWriter.Append(
					"leasegate-firstchance.log",
					"FIRST_CHANCE",
					$"{e.Exception.GetType().FullName}: {e.Exception.Message}");
			};
		}

		// Unhandled exceptions
		AppDomain.CurrentDomain.UnhandledException += (s, e) =>
		{
			crashLogWriter.Append(
				"leasegate-crash.log",
				"UNHANDLED",
				e.ExceptionObject?.ToString());
		};

		// Unobserved task exceptions
		TaskScheduler.UnobservedTaskException += (s, e) =>
		{
			crashLogWriter.Append(
				"leasegate-crash.log",
				"UNOBSERVED",
				e.Exception?.ToString());
			e.SetObserved();
		};

		// WinUI unhandled exceptions (important for UI thread crashes)
#if WINDOWS
		try
		{
			Microsoft.UI.Xaml.Application.Current.UnhandledException += (s, e) =>
			{
				crashLogWriter.Append(
					"leasegate-crash.log",
					"WINUI",
					e.Exception?.ToString() ?? e.Message);
				e.Handled = false; // keep default crash behavior
			};
		}
		catch
		{
			// Application.Current might not be set yet
		}
#endif
	}
}
