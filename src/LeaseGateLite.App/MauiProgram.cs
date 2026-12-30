using System.Diagnostics;
using LeaseGateLite.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.Handlers;

namespace LeaseGateLite.App;

public static class MauiProgram
{
	public static MauiApp CreateMauiApp()
	{
		HookCrashLogging();
		ConfigureAccessibilityFocusVisuals();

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
			using var currentProcess = Process.GetCurrentProcess();
			client.DefaultRequestHeaders.Add("X-Process-Name", currentProcess.ProcessName);
		})
		.AddHttpMessageHandler<DaemonAuthHandler>();

#if DEBUG
		builder.Logging.AddDebug();
#endif

		return builder.Build();
	}

	private static void ConfigureAccessibilityFocusVisuals()
	{
#if WINDOWS
		CheckBoxHandler.Mapper.AppendToMapping("HighContrastFocusVisual", (handler, _) => ApplyWindowsFocusVisual(handler.PlatformView));
		EditorHandler.Mapper.AppendToMapping("HighContrastFocusVisual", (handler, _) => ApplyWindowsFocusVisual(handler.PlatformView));
		EntryHandler.Mapper.AppendToMapping("HighContrastFocusVisual", (handler, _) => ApplyWindowsFocusVisual(handler.PlatformView));
		PickerHandler.Mapper.AppendToMapping("HighContrastFocusVisual", (handler, _) => ApplyWindowsFocusVisual(handler.PlatformView));
		SliderHandler.Mapper.AppendToMapping("HighContrastFocusVisual", (handler, _) => ApplyWindowsFocusVisual(handler.PlatformView));
		SwitchHandler.Mapper.AppendToMapping("HighContrastFocusVisual", (handler, _) => ApplyWindowsFocusVisual(handler.PlatformView));
#endif
	}

#if WINDOWS
	private static void ApplyWindowsFocusVisual(Microsoft.UI.Xaml.Controls.Control? control)
	{
		if (control is null)
		{
			return;
		}

		control.UseSystemFocusVisuals = true;
		control.FocusVisualPrimaryThickness = new Microsoft.UI.Xaml.Thickness(2);
		UpdateWindowsFocusBrush(control);
		control.ActualThemeChanged -= OnWindowsControlActualThemeChanged;
		control.ActualThemeChanged += OnWindowsControlActualThemeChanged;
	}

	private static void OnWindowsControlActualThemeChanged(Microsoft.UI.Xaml.FrameworkElement sender, object args)
	{
		if (sender is Microsoft.UI.Xaml.Controls.Control control)
		{
			UpdateWindowsFocusBrush(control);
		}
	}

	private static void UpdateWindowsFocusBrush(Microsoft.UI.Xaml.Controls.Control control)
	{
		// FocusRingDark (#93C5FD, >= 8.31:1 on dark surfaces) / FocusRingLight (#1A56DB, >= 5.67:1 on light surfaces)
		var isDark = control.ActualTheme == Microsoft.UI.Xaml.ElementTheme.Dark
			|| (control.ActualTheme == Microsoft.UI.Xaml.ElementTheme.Default
				&& Application.Current?.RequestedTheme == AppTheme.Dark);

		var color = isDark
			? Windows.UI.Color.FromArgb(0xFF, 0x93, 0xC5, 0xFD)
			: Windows.UI.Color.FromArgb(0xFF, 0x1A, 0x56, 0xDB);
		control.FocusVisualPrimaryBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(color);
	}
#endif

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
		catch (Exception ex)
		{
			Debug.WriteLine($"WinUI UnhandledException registration skipped: {ex.Message}");
		}
#endif
	}
}
