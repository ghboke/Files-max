// Copyright (c) Files Community
// Licensed under the MIT License.

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32;
using System.Text;
using System.Windows.Input;
using Windows.ApplicationModel;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;

namespace Files.App.ViewModels.Settings
{
	/// <summary>
	/// Represents view model of <see cref="Views.Settings.AboutPage"/>.
	/// </summary>
	public sealed partial class AboutViewModel : ObservableObject
	{
		// Dependency injections

		private IGeneralSettingsService GeneralSettingsService { get; } = Ioc.Default.GetRequiredService<IGeneralSettingsService>();
		private FilesMaxUpdateService UpdateService { get; } = Ioc.Default.GetRequiredService<FilesMaxUpdateService>();

		// Properties

		public string Version
			=> string.Format($"{Strings.SettingsAboutVersionTitle.GetLocalizedResource()} {AppVersion.Major}.{AppVersion.Minor}.{AppVersion.Build}");

		public string AppName
			=> AppRuntimeCompat.DisplayName;

		public PackageVersion AppVersion
			=> AppRuntimeCompat.AppPackageVersion;

		public string FilesMaxRepoUrl
			=> Constants.ExternalUrl.FilesMaxRepoUrl;

		public string OriginalFilesRepoUrl
			=> Constants.ExternalUrl.GitHubRepoUrl;

		public string UpdateStatusMessage
			=> UpdateService.StatusMessage;

		public bool IsCheckingUpdate
			=> UpdateService.IsChecking;

		public bool CanCheckForUpdates
			=> !UpdateService.IsChecking;

		public bool IsUpdateAvailable
			=> UpdateService.IsUpdateAvailable;

		public string UpdateActionButtonText
			=> UpdateService.IsUpdateAvailable ? $"下载 v{UpdateService.LatestVersion}" : "检查更新";

		public bool CanShowChangelog
			=> UpdateService.HasChangelogEndpoint;

		public ObservableCollection<OpenSourceLibraryItem> OpenSourceLibraries { get; }

		// Commands

		public ICommand CopyAppVersionCommand { get; }
		public ICommand CopyWindowsVersionCommand { get; }
		public ICommand OpenLogLocationCommand { get; }
		public ICommand OpenFilesMaxRepoCommand { get; }
		public ICommand OpenOriginalFilesRepoCommand { get; }
		public ICommand CheckForUpdatesCommand { get; }
		public ICommand ViewChangelogCommand { get; }

		// Constructor

		/// <summary>
		/// Initializes an instance of <see cref="AboutViewModel"/> class.
		/// </summary>
		public AboutViewModel()
		{
			OpenSourceLibraries =
			[
				new ("https://github.com/omar/ByteSize", "ByteSize"),
				new ("https://github.com/CommunityToolkit/dotnet", "CommunityToolkit.Mvvm"),
				new ("https://github.com/DiscUtils/DiscUtils", "DiscUtils.Udf"),
				new ("https://github.com/robinrodricks/FluentFTP", "FluentFTP"),
				new ("https://github.com/libgit2/libgit2sharp", "libgit2sharp"),
				new ("https://github.com/jeffijoe/messageformat.net", "MessageFormat"),
				new ("https://github.com/dotnet/efcore", "EF Core for SQLite"),
				new ("https://github.com/dotnet/runtime", "Microsoft.Extensions"),
				new ("https://github.com/files-community/SevenZipSharp", "SevenZipSharp"),
				new ("https://sourceforge.net/projects/sevenzip", "7zip"),
				new ("https://github.com/ericsink/SQLitePCL.raw", "PCL for SQLite"),
				new ("https://github.com/microsoft/WindowsAppSDK", "WindowsAppSDK"),
				new ("https://github.com/microsoft/microsoft-ui-xaml", "WinUI 3"),
				new ("https://github.com/microsoft/Win2D", "Win2D"),
				new ("https://github.com/CommunityToolkit/Windows", "Windows Community Toolkit"),
				new ("https://github.com/mono/taglib-sharp", "TagLibSharp"),
				new ("https://github.com/microsoft/CsWin32", "CsWin32"),
				new ("https://github.com/microsoft/CsWinRT", "CsWinRT"),
				new ("https://github.com/GihanSoft/NaturalStringComparer", "NaturalStringComparer"),
				new ("https://github.com/leeqwind/PESignAnalyzer", "PESignAnalyzer"),
			];

			CopyAppVersionCommand = new RelayCommand(CopyAppVersion);
			CopyWindowsVersionCommand = new RelayCommand(CopyWindowsVersion);
			OpenFilesMaxRepoCommand = new AsyncRelayCommand(DoOpenFilesMaxRepo);
			OpenOriginalFilesRepoCommand = new AsyncRelayCommand(DoOpenOriginalFilesRepo);
			OpenLogLocationCommand = new AsyncRelayCommand(OpenLogLocation);
			CheckForUpdatesCommand = new AsyncRelayCommand(DoCheckOrDownloadUpdateAsync);
			ViewChangelogCommand = new AsyncRelayCommand(DoViewChangelogAsync);

			UpdateService.PropertyChanged += UpdateService_PropertyChanged;
		}

		private void UpdateService_PropertyChanged(object? sender, PropertyChangedEventArgs e)
		{
			switch (e.PropertyName)
			{
				case nameof(FilesMaxUpdateService.StatusMessage):
					OnPropertyChanged(nameof(UpdateStatusMessage));
					break;
				case nameof(FilesMaxUpdateService.IsChecking):
					OnPropertyChanged(nameof(IsCheckingUpdate));
					OnPropertyChanged(nameof(CanCheckForUpdates));
					break;
				case nameof(FilesMaxUpdateService.IsUpdateAvailable):
				case nameof(FilesMaxUpdateService.LatestVersion):
					OnPropertyChanged(nameof(IsUpdateAvailable));
					OnPropertyChanged(nameof(UpdateActionButtonText));
					break;
			}
		}

		// Methods

		private async Task DoCheckOrDownloadUpdateAsync()
		{
			if (UpdateService.IsUpdateAvailable)
			{
				await UpdateService.DownloadUpdatesAsync();
				return;
			}

			await UpdateService.CheckForUpdatesManualAsync();
			if (UpdateService.IsUpdateAvailable)
				await UpdateService.DownloadUpdatesAsync();
		}

		private async Task DoViewChangelogAsync()
		{
			var items = await UpdateService.FetchChangelogAsync();
			if (MainWindow.Instance.Content?.XamlRoot is not { } xamlRoot)
				return;

			var sb = new StringBuilder();
			if (items.Count == 0)
			{
				sb.AppendLine("暂时无法获取更新日志，请稍后重试。");
			}
			else
			{
				foreach (var item in items)
				{
					var datePart = string.IsNullOrWhiteSpace(item.PublishedAt) ? string.Empty : $"  ({item.PublishedAt})";
					sb.AppendLine($"v{item.Version}{datePart}");
					sb.AppendLine(string.IsNullOrWhiteSpace(item.Changelog) ? "常规更新与优化" : item.Changelog.Trim());
					sb.AppendLine();
				}
			}

			var dialog = new ContentDialog
			{
				XamlRoot = xamlRoot,
				Title = "Files Max 更新日志",
				Content = new ScrollViewer
				{
					MaxHeight = 360,
					Content = new TextBlock
					{
						Text = sb.ToString().TrimEnd(),
						TextWrapping = TextWrapping.Wrap,
						IsTextSelectionEnabled = true,
					},
				},
				CloseButtonText = "关闭",
				DefaultButton = ContentDialogButton.Close,
			};

			await dialog.TryShowAsync();
		}

		private async Task<bool> OpenLogLocation()
		{
			await Launcher.LaunchFolderAsync(await AppRuntimeCompat.GetLocalFolderAsync()).AsTask();

			// TODO: Move this to an application service
			// Detect if Files is set as the default file manager
			using var subkey = Registry.ClassesRoot.OpenSubKey(@"Folder\shell\open\command");
			var command = (string?)subkey?.GetValue(string.Empty);

			// Close the settings dialog if Files is the default file manager
			if (!string.IsNullOrEmpty(command) && command.Contains("Files.App.Launcher.exe"))
				UIHelpers.CloseAllDialogs();

			return true;
		}

		public Task DoOpenFilesMaxRepo()
		{
			return Launcher.LaunchUriAsync(new Uri(Constants.ExternalUrl.FilesMaxRepoUrl)).AsTask();
		}

		public Task DoOpenOriginalFilesRepo()
		{
			return Launcher.LaunchUriAsync(new Uri(Constants.ExternalUrl.GitHubRepoUrl)).AsTask();
		}

		public void CopyAppVersion()
		{
			SafetyExtensions.IgnoreExceptions(() =>
			{
				DataPackage dataPackage = new DataPackage();
				dataPackage.RequestedOperation = DataPackageOperation.Copy;
				dataPackage.SetText(GetAppVersion());
				Clipboard.SetContent(dataPackage);
			});
		}

		public void CopyWindowsVersion()
		{
			SafetyExtensions.IgnoreExceptions(() =>
			{
				DataPackage dataPackage = new DataPackage();
				dataPackage.RequestedOperation = DataPackageOperation.Copy;
				dataPackage.SetText(GetWindowsVersion());
				Clipboard.SetContent(dataPackage);
			});
		}

		public string GetAppVersion()
		{
			return $"{AppVersion.Major}.{AppVersion.Minor}.{AppVersion.Build}";
		}

		public string GetWindowsVersion()
		{
			ulong v = ulong.Parse(Windows.System.Profile.AnalyticsInfo.VersionInfo.DeviceFamilyVersion);
			return $"{(v >> 48) & 0xFFFF}.{(v >> 32) & 0xFFFF}.{(v >> 16) & 0xFFFF}.{v & 0xFFFF}";
		}
	}
}
