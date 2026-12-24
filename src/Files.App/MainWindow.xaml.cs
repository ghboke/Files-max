// Copyright (c) Files Community
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using System.IO;
using System.Runtime.InteropServices;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using Windows.Storage;
using Windows.Win32.Foundation;
using WinRT;
using IO = System.IO;

namespace Files.App
{
	public sealed partial class MainWindow : WindowEx
	{
		private static MainWindow? _Instance;
		public static MainWindow Instance => _Instance ??= new();

		private bool CanWindowToFront { get; set; } = true;
		private readonly Lock _canWindowToFrontLock = new();
		private bool _isWindowIconInitialized;
		private bool _isElevatedDropInitialized;
		private ElevatedWindowDropTarget? _elevatedDropTarget;
		internal bool IsNativeDragging { get; set; }

		protected override bool PersistPlacement => true;

		public MainWindow() : base(416, 316)
		{
			InitializeComponent();

			ExtendsContentIntoTitleBar = true;
			Title = "Files";
			AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
			AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
			AppWindow.TitleBar.ButtonPressedBackgroundColor = Colors.Transparent;
			AppWindow.TitleBar.ButtonHoverBackgroundColor = Colors.Transparent;
		}

		private void InitializeWindowIcon()
		{
			if (_isWindowIconInitialized)
				return;

			AppWindow.SetIcon(AppLifecycleHelper.AppIconPath);
			_isWindowIconInitialized = true;
		}

		internal async Task<bool> ActivateWithBackdropAsync()
		{
			var rootFrame = EnsureWindowIsInitialized();
			if (rootFrame is null)
				return false;

			// Submit the initial content and backdrop before the window's normal show animation.
			await CompositionTarget.GetCompositorForCurrentThread().RequestCommitAsync();

			var firstFrame = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			CompositionTarget.Rendered += OnRendered;
			Closed += OnClosed;
			try
			{
				Activate();
				// Let the initial content paint before starting the remaining initialization.
				return await firstFrame.Task;
			}
			finally
			{
				CompositionTarget.Rendered -= OnRendered;
				Closed -= OnClosed;
			}

			void OnRendered(object? sender, RenderedEventArgs args)
			{
				if (rootFrame.IsLoaded)
					firstFrame.TrySetResult(true);
			}

			void OnClosed(object sender, WindowEventArgs args)
				=> firstFrame.TrySetResult(false);
		}

		public void ShowSplashScreen()
		{
			var rootFrame = EnsureWindowIsInitialized();

			rootFrame?.Navigate(typeof(SplashScreenPage));
		}

		internal void ShowMainPage()
		{
			EnsureWindowIsInitialized()?.Navigate(typeof(MainPage),
				new MainPageNavigationArguments { DeferInitialization = true }, new SuppressNavigationTransitionInfo());
		}

		[DynamicWindowsRuntimeCast(typeof(OverlappedPresenter))]
		public async Task InitializeApplicationAsync(object? activatedEventArgs)
		{
			var rootFrame = EnsureWindowIsInitialized();

			if (rootFrame is null)
				return;

			switch (activatedEventArgs)
			{
				case ILaunchActivatedEventArgs launchArgs:
					if (launchArgs.Arguments is not null &&
						(CommandLineParser.SplitArguments(launchArgs.Arguments, true)[0].EndsWith($"files-max.exe", StringComparison.OrdinalIgnoreCase)
						|| CommandLineParser.SplitArguments(launchArgs.Arguments, true)[0].EndsWith($"files-max", StringComparison.OrdinalIgnoreCase)
						|| CommandLineParser.SplitArguments(launchArgs.Arguments, true)[0].Equals(Path.Join(AppRuntimeCompat.InstalledPath, "Files.exe"), StringComparison.OrdinalIgnoreCase)
						|| (!AppRuntimeCompat.IsPackaged && CommandLineParser.SplitArguments(launchArgs.Arguments, true)[0].EndsWith("Files.exe", StringComparison.OrdinalIgnoreCase))))
					{
						// WINUI3: When launching from commandline the argument is not ICommandLineActivatedEventArgs (#10370)
						var ppm = CommandLineParser.ParseUntrustedCommands(launchArgs.Arguments);
						if (ppm.IsEmpty())
							rootFrame.Navigate(typeof(MainPage), null, new SuppressNavigationTransitionInfo());
						else
							await InitializeFromCmdLineArgsAsync(rootFrame, ppm, Program.ConsumeLaunchCwd());
					}
					else if (rootFrame.Content is null || rootFrame.Content is SplashScreenPage || !MainPageViewModel.AppInstances.Any())
					{
						// When the navigation stack isn't restored navigate to the first page,
						// configuring the new page by passing required information as a navigation parameter
						rootFrame.Navigate(typeof(MainPage), launchArgs.Arguments, new SuppressNavigationTransitionInfo());
					}
					else if (!(string.IsNullOrEmpty(launchArgs.Arguments) && MainPageViewModel.AppInstances.Count > 0))
					{
						// Bring to foreground (#14730)
						Win32Helper.BringToForegroundEx(new(WindowHandle));

						await NavigationHelpers.AddNewTabByPathAsync(typeof(ShellPanesPage), launchArgs.Arguments, true);
					}
					else
					{
						rootFrame.Navigate(typeof(MainPage), null, new SuppressNavigationTransitionInfo());
					}
					break;

				case IProtocolActivatedEventArgs eventArgs:
					if (eventArgs.Uri.AbsoluteUri == "files-max:" || !eventArgs.Uri.Query.Contains('='))
					{
						rootFrame.Navigate(typeof(MainPage), null, new SuppressNavigationTransitionInfo());

						// Bring to foreground (#14730)
						Win32Helper.BringToForegroundEx(new(WindowHandle));

						// Ensure app-level keyboard shortcuts work immediately after Win+E activation.
						_ = EnsureContentHasKeyboardFocusAsync();
					}
					else
					{
						var parsedArgs = eventArgs.Uri.Query.TrimStart('?').Split('=');
						var unescapedValue = Uri.UnescapeDataString(parsedArgs[1].Split('&')[0]);
						if (parsedArgs[0] == "tab" && parsedArgs.Length > 3 &&
							int.TryParse(parsedArgs[2].Split('&')[0], out var dx) &&
							int.TryParse(parsedArgs[3], out var dy))
							AppWindow?.Move(new(dx - 100, dy - 16));
						var folderResult = await FilesystemTasks.Wrap(() => StorageFolder.GetFolderFromPathAsync(unescapedValue).AsTask());
						if (folderResult.Result is { } folder && !string.IsNullOrEmpty(folder.Path))
						{
							// Convert short name to long name (#6190)
							unescapedValue = folder.Path;
						}
						switch (parsedArgs[0])
						{
							case "tab":
								rootFrame.Navigate(typeof(MainPage),
									new MainPageNavigationArguments() { Parameter = TabBarItemParameter.Deserialize(unescapedValue), IgnoreStartupSettings = true },
									new SuppressNavigationTransitionInfo());
								break;

							case "folder":
								rootFrame.Navigate(typeof(MainPage),
									new MainPageNavigationArguments() { Parameter = unescapedValue, IgnoreStartupSettings = true },
									new SuppressNavigationTransitionInfo());
								break;

							case "cmd":
								var ppm = CommandLineParser.ParseUntrustedCommands(unescapedValue);
								if (ppm.IsEmpty())
									rootFrame.Navigate(typeof(MainPage), null, new SuppressNavigationTransitionInfo());
								else
									await InitializeFromCmdLineArgsAsync(rootFrame, ppm, Environment.CurrentDirectory);
								break;
							default:
								rootFrame.Navigate(typeof(MainPage), null, new SuppressNavigationTransitionInfo());
								break;
						}
					}
					break;

				case ICommandLineActivatedEventArgs cmdLineArgs:
					var operation = cmdLineArgs.Operation;
					var cmdLineString = operation.Arguments;
					var activationPath = operation.CurrentDirectoryPath;

					var parsedCommands = CommandLineParser.ParseUntrustedCommands(cmdLineString);
					if (parsedCommands is not null && parsedCommands.Count > 0)
					{
						await InitializeFromCmdLineArgsAsync(rootFrame, parsedCommands, activationPath);
					}
					else
					{
						rootFrame.Navigate(typeof(MainPage), null, new SuppressNavigationTransitionInfo());
					}
					break;

				case IFileActivatedEventArgs fileArgs:
					try
					{
						if (fileArgs.Files is null || fileArgs.Files.Count == 0)
						{
							break;
						}

						var index = 0;
						if (rootFrame.Content is null || rootFrame.Content is SplashScreenPage || !MainPageViewModel.AppInstances.Any())
						{
							// When the navigation stack isn't restored navigate to the first page,
							// configuring the new page by passing required information as a navigation parameter
							rootFrame.Navigate(typeof(MainPage), fileArgs.Files.First().Path, new SuppressNavigationTransitionInfo());
							index = 1;
						}
						else
						{
							// Bring to foreground (#14730)
							Win32Helper.BringToForegroundEx(new(WindowHandle));
						}

						for (; index < fileArgs.Files.Count; index++)
						{
							await NavigationHelpers.AddNewTabByPathAsync(typeof(ShellPanesPage), fileArgs.Files[index].Path, true);
						}
					}
					catch (Exception ex)
					{
						App.Logger.LogWarning(ex, "Failed to open files.");
						if (rootFrame.Content is null || rootFrame.Content is SplashScreenPage || !MainPageViewModel.AppInstances.Any())
							rootFrame.Navigate(typeof(MainPage), null, new SuppressNavigationTransitionInfo());
						else
							Win32Helper.BringToForegroundEx(new(WindowHandle));
					}
					break;

				case IStartupTaskActivatedEventArgs startupArgs:
					// Just launch the app with no arguments
					rootFrame.Navigate(typeof(MainPage), null, new SuppressNavigationTransitionInfo());
					break;

				default:
					// Just launch the app with no arguments
					rootFrame.Navigate(typeof(MainPage), null, new SuppressNavigationTransitionInfo());
					break;
			}

			var appWindow = AppWindow;
			if (appWindow is not null && !appWindow.IsVisible)
			{
				appWindow.Show();
				Activate();

				// Bring to foreground (#14730) in case Activate() doesn't
				Win32Helper.BringToForegroundEx(new(WindowHandle));
			}

			if (Windows.Win32.PInvoke.IsIconic(new(WindowHandle)) && appWindow?.Presenter is OverlappedPresenter overlapped)
				overlapped.Restore();
		}

		private async Task EnsureContentHasKeyboardFocusAsync()
		{
			await Task.Delay(100);
			Ioc.Default.GetService<IContentPageContext>()?.ShellPage?.PaneHolder?.FocusActivePane();
		}

		[DynamicWindowsRuntimeCast(typeof(Frame))]
		private Frame? EnsureWindowIsInitialized()
		{
			try
			{
				// NOTE:
				//  Do not repeat app initialization when the Window already has content,
				//  just ensure that the window is active
				if (Instance.Content is not Frame rootFrame)
				{
					// Create a Frame to act as the navigation context and navigate to the first page
					rootFrame = new() { CacheSize = 1 };
					rootFrame.Loaded += (_, _) =>
					{
						if (!_isWindowIconInitialized)
							rootFrame.RunAfterNextRender(InitializeWindowIcon);
						if (!_isElevatedDropInitialized)
							rootFrame.RunAfterNextRender(InitializeElevatedDropFallback);
					};
					rootFrame.NavigationFailed += (s, e) =>
					{
						throw new Exception("Failed to load Page " + e.SourcePageType.FullName);
					};

					// Place the frame in the current Window
					Instance.Content = rootFrame;
					Ioc.Default.GetRequiredService<IAppThemeModeService>().SetAppThemeMode(this, callThemeModeChangedEvent: false);
					Ioc.Default.GetRequiredService<IResourcesService>().LoadAppResources(Ioc.Default.GetRequiredService<IAppearanceSettingsService>());
				}

				if (SystemBackdrop is null)
				{
					// Initialize the active material directly instead of transitioning from its inactive fallback.
					var backdrop = new AppSystemBackdrop();
					backdrop.SetInputActive(true);
					SystemBackdrop = backdrop;
				}

				return rootFrame;
			}
			catch (COMException)
			{
				return null;
			}
		}

		private async Task InitializeFromCmdLineArgsAsync(Frame rootFrame, ParsedCommands parsedCommands, string activationPath = "")
		{
			async Task PerformNavigationAsync(string? payload, string? selectItem = null)
			{
				if (!string.IsNullOrEmpty(payload))
				{
					payload = ShellHelpers.ResolveShellPath(payload);
					var folderResult = await FilesystemTasks.Wrap(() => StorageFolder.GetFolderFromPathAsync(payload).AsTask());
					if (folderResult.Result is { } folder && !string.IsNullOrEmpty(folder.Path))
						payload = folder.Path; // Convert short name to long name (#6190)
				}

				var generalSettingsService = Ioc.Default.GetService<IGeneralSettingsService>();

				double boundsWidth = 0;
				try
				{
					boundsWidth = Bounds.Width;
				}
				catch (Exception ex)
				{
					// Handle exception in case WinUI Windows is closed
					// (see https://github.com/files-community/Files/issues/15599)

					App.Logger.LogWarning(ex, ex.Message);
					return;
				}

				var paneNavigationArgs = new PaneNavigationArguments
				{
					LeftPaneNavPathParam = payload,
					LeftPaneSelectItemParam = selectItem,
					RightPaneNavPathParam = boundsWidth > Constants.UI.MultiplePaneWidthThreshold && (generalSettingsService?.AlwaysOpenDualPaneInNewTab ?? false) ? "Home" : null,
				};

				if (rootFrame.Content is MainPage && MainPageViewModel.AppInstances.Any())
				{
					// Bring to foreground (#14730)
					Win32Helper.BringToForegroundEx(new(WindowHandle));

					var existingTabIndex = MainPageViewModel.AppInstances
						.Select((tabItem, idx) => new { tabItem, idx })
						.FirstOrDefault(x =>
							x.tabItem.NavigationParameter!.NavigationParameter is PaneNavigationArguments paneArgs &&
							(paneNavigationArgs.LeftPaneNavPathParam == paneArgs.LeftPaneNavPathParam ||
							paneNavigationArgs.LeftPaneNavPathParam == paneArgs.RightPaneNavPathParam))?.idx ?? -1;

					if (existingTabIndex >= 0)
						App.AppModel.TabStripSelectedIndex = existingTabIndex;
					else
						await NavigationHelpers.AddNewTabByParamAsync(typeof(ShellPanesPage), paneNavigationArgs);
				}
				else
					rootFrame.Navigate(typeof(MainPage), paneNavigationArgs, new SuppressNavigationTransitionInfo());
			}
			foreach (var command in parsedCommands)
			{
				switch (command.Type)
				{
					case ParsedCommandType.OpenDirectory:
					case ParsedCommandType.OpenPath:
					case ParsedCommandType.ExplorerShellCommand:
						var selectItemCommand = parsedCommands.FirstOrDefault(x => x.Type == ParsedCommandType.SelectItem);
						await PerformNavigationAsync(command.Payload, selectItemCommand?.Payload);
						break;

					case ParsedCommandType.SelectItem:
						if (IO.Path.IsPathRooted(command.Payload))
							await PerformNavigationAsync(IO.Path.GetDirectoryName(command.Payload), IO.Path.GetFileName(command.Payload));
						break;

					case ParsedCommandType.TagFiles:
						var tagService = Ioc.Default.GetRequiredService<IFileTagsSettingsService>();
						var tag = tagService.GetTagsByName(command.Payload).FirstOrDefault();
						foreach (var file in command.Args.Skip(1))
						{
							var fileFRN = await FilesystemTasks.Wrap(() => StorageHelpers.ToStorageItem<IStorageItem>(file))
								.OnSuccess(item => FileTagsHelper.GetFileFRN(item));
							if (fileFRN is not null)
							{
								var tagUid = tag is not null ? new[] { tag.Uid } : [];
								var dbInstance = FileTagsHelper.GetDbInstance();
								dbInstance.SetTags(file, fileFRN, tagUid);
								await FileTagsHelper.WriteFileTagAsync(file, tagUid);
							}
						}
						break;

					case ParsedCommandType.Unknown:
						if (command.Payload.Equals("."))
						{
							await PerformNavigationAsync(activationPath);
						}
						else
						{
							if (!string.IsNullOrEmpty(command.Payload))
							{
								var target = IO.Path.GetFullPath(IO.Path.Combine(activationPath, command.Payload));
								await PerformNavigationAsync(target);
							}
							else
							{
								await PerformNavigationAsync(null);
							}
						}
						break;

					case ParsedCommandType.OutputPath:
						App.OutputPath = command.Payload;
						break;
				}
			}
		}

		public bool SetCanWindowToFront(bool canWindowToFront)
		{
			lock (_canWindowToFrontLock)
			{
				if (CanWindowToFront != canWindowToFront)
				{
					CanWindowToFront = canWindowToFront;
					return true;
				}
				return false;
			}
		}

		private unsafe void InitializeElevatedDropFallback()
		{
			if (_isElevatedDropInitialized)
				return;

			var securityService = Ioc.Default.GetService<IWindowsSecurityService>();
			if (securityService?.IsAppElevated() != true)
				return;

			_isElevatedDropInitialized = true;

			try
			{
				var mainHwnd = new HWND(WindowHandle);
				if (mainHwnd.IsNull)
					return;

				// WinUI 3's WinRT CoreDragDropManager fails when running elevated (WindowsAppSDK #4433).
				// Revoke broken WinRT drop targets on the HWND tree and register a native OLE IDropTarget + IDropTargetHelper.
				Windows.Win32.PInvoke.OleInitialize(null);
				RevokeDragDropRecursive(mainHwnd);

				const uint WM_DROPFILES = 0x0233;
				const uint WM_COPYDATA = 0x004A;
				const uint WM_COPYGLOBALDATA = 0x0049;

				Windows.Win32.PInvoke.ChangeWindowMessageFilterEx(mainHwnd, WM_DROPFILES, Windows.Win32.UI.WindowsAndMessaging.WINDOW_MESSAGE_FILTER_ACTION.MSGFLT_ALLOW, null);
				Windows.Win32.PInvoke.ChangeWindowMessageFilterEx(mainHwnd, WM_COPYDATA, Windows.Win32.UI.WindowsAndMessaging.WINDOW_MESSAGE_FILTER_ACTION.MSGFLT_ALLOW, null);
				Windows.Win32.PInvoke.ChangeWindowMessageFilterEx(mainHwnd, WM_COPYGLOBALDATA, Windows.Win32.UI.WindowsAndMessaging.WINDOW_MESSAGE_FILTER_ACTION.MSGFLT_ALLOW, null);

				_elevatedDropTarget = new ElevatedWindowDropTarget(this);
				var regHr = Windows.Win32.PInvoke.RegisterDragDrop(mainHwnd, _elevatedDropTarget);
				if (regHr.Failed)
				{
					App.Logger.LogWarning("RegisterDragDrop failed (0x{Hr:X8}); falling back to DragAcceptFiles.", (uint)regHr.Value);
					Windows.Win32.PInvoke.DragAcceptFiles(mainHwnd, true);
				}
				else
				{
					App.Logger.LogInformation("Elevated OLE IDropTarget registered (hwnd=0x{Hwnd:X}).", (nint)mainHwnd.Value);
					Closed += (_, _) =>
					{
						try { Windows.Win32.PInvoke.RevokeDragDrop(mainHwnd); } catch { }
						_elevatedDropTarget = null;
					};
				}
			}
			catch (Exception ex)
			{
				App.Logger.LogWarning(ex, "Failed to initialize elevated Win32 drag-and-drop fallback.");
			}
		}

		private static unsafe void RevokeDragDropRecursive(HWND parent)
		{
			Windows.Win32.PInvoke.RevokeDragDrop(parent);
			HWND child = HWND.Null;
			while (true)
			{
				child = Windows.Win32.PInvoke.FindWindowEx(parent, child, (PCWSTR)null, (PCWSTR)null);
				if (child.IsNull)
					break;
				RevokeDragDropRecursive(child);
			}
		}

		private void HandleWin32DropFiles(WPARAM wParam)
		{
			var hDrop = new Windows.Win32.UI.Shell.HDROP((nint)wParam.Value);
			var droppedPaths = new List<string>();
			System.Drawing.Point dropPointPx = default;

			var mainHwnd = new HWND(WindowHandle);
			try
			{
				if (Windows.Win32.PInvoke.GetCursorPos(out var screenPt) && Windows.Win32.PInvoke.ScreenToClient(mainHwnd, ref screenPt))
					dropPointPx = screenPt;
				else
					Windows.Win32.PInvoke.DragQueryPoint(hDrop, out dropPointPx);

				uint count = Windows.Win32.PInvoke.DragQueryFile(hDrop, uint.MaxValue, Span<char>.Empty);
				for (uint i = 0; i < count; i++)
				{
					uint needed = Windows.Win32.PInvoke.DragQueryFile(hDrop, i, Span<char>.Empty);
					if (needed == 0)
						continue;

					char[] buffer = new char[needed + 1];
					uint copied = Windows.Win32.PInvoke.DragQueryFile(hDrop, i, buffer);
					if (copied > 0)
						droppedPaths.Add(new string(buffer, 0, (int)copied));
				}
			}
			finally
			{
				Windows.Win32.PInvoke.DragFinish(hDrop);
			}

			if (droppedPaths.Count == 0)
				return;

			var forceCopy = (Windows.Win32.PInvoke.GetKeyState(0x11 /* VK_CONTROL */) & 0x8000) != 0;
			var forceMove = (Windows.Win32.PInvoke.GetKeyState(0x10 /* VK_SHIFT */) & 0x8000) != 0;

			DispatcherQueue.TryEnqueue(async () =>
			{
				try
				{
					var scale = (Content as FrameworkElement)?.XamlRoot?.RasterizationScale ?? 1.0;
					var dropPointDips = new Windows.Foundation.Point(dropPointPx.X / scale, dropPointPx.Y / scale);
					var paneHolder = Ioc.Default.GetService<IContentPageContext>()?.ShellPage?.PaneHolder
						?? (MainPageViewModel.AppInstances.ElementAtOrDefault(App.AppModel.TabStripSelectedIndex)?.TabItemContent as IShellPanesPage)
						?? (MainPageViewModel.AppInstances.FirstOrDefault()?.TabItemContent as IShellPanesPage);

					if (paneHolder is not null)
						await paneHolder.HandleExternalFileDropAsync(droppedPaths, dropPointDips, forceCopy, forceMove);
				}
				catch (Exception ex)
				{
					App.Logger.LogWarning(ex, "Failed to handle elevated Win32 file drop.");
				}
			});
		}

		protected override bool OnWindowMessageReceived(uint message, WPARAM wParam, LPARAM lParam, ref LRESULT result)
		{
			const uint WM_SETCURSOR = 0x0020;
			const uint WM_DROPFILES = 0x0233;

			if (IsNativeDragging && message == WM_SETCURSOR)
			{
				result = new(1);
				return true;
			}
			else if ((!CanWindowToFront) && message == Windows.Win32.PInvoke.WM_WINDOWPOSCHANGING)
			{
				Win32Helper.ForceWindowPosition(lParam.Value);
				return true;
			}
			else if (message == Windows.Win32.PInvoke.WM_MENUCHAR && (wParam.Value & 0xFFFF) == '\r')
			{
				result = new(Win32PInvoke.MNC_CLOSE << 16);
				return true;
			}
			else if (message == WM_DROPFILES)
			{
				HandleWin32DropFiles(wParam);
				result = default;
				return true;
			}

			return false;
		}
	}
}
