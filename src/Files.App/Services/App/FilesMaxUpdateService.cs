// Copyright (c) Files Community
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Windows.System;

namespace Files.App.Services
{
	public sealed partial class FilesMaxUpdateService : ObservableObject, IUpdateService
	{
		private const string LastCheckTicksKey = "FilesMax.LastUpdateCheckUtcTicks";
		private const string MinCheckIntervalKey = "FilesMax.MinCheckIntervalSeconds";
		private const string InstallIdKey = "FilesMax.InstallId";
		private const string GitHubLatestReleaseApi = "https://api.github.com/repos/ghboke/Files-max/releases/latest";

		private static readonly HttpClient DirectHttpClient = new(new SocketsHttpHandler
		{
			UseProxy = false,
			PooledConnectionLifetime = TimeSpan.FromMinutes(2),
		})
		{
			Timeout = TimeSpan.FromSeconds(15),
		};

		private static readonly HttpClient PublicHttpClient = CreatePublicHttpClient();

		private readonly SemaphoreSlim _checkLock = new(1, 1);

		private bool _isUpdateAvailable;
		public bool IsUpdateAvailable
		{
			get => _isUpdateAvailable;
			private set => SetProperty(ref _isUpdateAvailable, value);
		}

		private bool _isUpdating;
		public bool IsUpdating
		{
			get => _isUpdating;
			private set => SetProperty(ref _isUpdating, value);
		}

		private int _updateProgress;
		public int UpdateProgress
		{
			get => _updateProgress;
			private set => SetProperty(ref _updateProgress, value);
		}

		public bool IsAppUpdated => AppLifecycleHelper.IsAppUpdated;

		public bool AreReleaseNotesAvailable => false;

		private bool _isChecking;
		public bool IsChecking
		{
			get => _isChecking;
			private set => SetProperty(ref _isChecking, value);
		}

		private string? _latestVersion;
		public string? LatestVersion
		{
			get => _latestVersion;
			private set => SetProperty(ref _latestVersion, value);
		}

		private string? _latestChangelog;
		public string? LatestChangelog
		{
			get => _latestChangelog;
			private set => SetProperty(ref _latestChangelog, value);
		}

		private string _downloadUrl = Constants.ExternalUrl.GitHubReleasesUrl;
		public string DownloadUrl
		{
			get => _downloadUrl;
			private set => SetProperty(ref _downloadUrl, value);
		}

		private bool _isForceUpdate;
		public bool IsForceUpdate
		{
			get => _isForceUpdate;
			private set => SetProperty(ref _isForceUpdate, value);
		}

		private string _statusMessage = "点击检查是否有新版本";
		public string StatusMessage
		{
			get => _statusMessage;
			private set => SetProperty(ref _statusMessage, value);
		}

		public bool HasChangelogEndpoint => !string.IsNullOrWhiteSpace(UpdateSecrets.ChangelogUrl);

		private static HttpClient CreatePublicHttpClient()
		{
			var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
			client.DefaultRequestHeaders.UserAgent.ParseAdd("FilesMax/1.0");
			client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
			return client;
		}

		public Task CheckForUpdatesAsync()
			=> CheckForUpdatesInternalAsync(force: false);

		public Task CheckForUpdatesManualAsync()
			=> CheckForUpdatesInternalAsync(force: true);

		public Task CheckForReleaseNotesAsync()
			=> Task.CompletedTask;

		public Task CheckAndUpdateFilesLauncherAsync()
		{
			if (AppRuntimeCompat.IsPackaged)
				return Task.CompletedTask;

			return Task.Run(() =>
			{
				try
				{
					var dataPath = Environment.ExpandEnvironmentVariables("%LocalAppData%\\Files");
					var deployedLauncher = System.IO.Path.Combine(dataPath, "Files.App.Launcher.exe");
					if (!System.IO.File.Exists(deployedLauncher))
						return;

					var bundledLauncher = System.IO.Path.Combine(AppRuntimeCompat.InstalledPath, "Assets", "FilesOpenDialog", "Files.App.Launcher.exe");
					if (System.IO.File.Exists(bundledLauncher))
					{
						var srcInfo = new System.IO.FileInfo(bundledLauncher);
						var dstInfo = new System.IO.FileInfo(deployedLauncher);
						if (srcInfo.Length != dstInfo.Length || srcInfo.LastWriteTimeUtc > dstInfo.LastWriteTimeUtc)
							System.IO.File.Copy(bundledLauncher, deployedLauncher, true);
					}

					if (!string.IsNullOrWhiteSpace(Environment.ProcessPath))
						System.IO.File.WriteAllText(System.IO.Path.Combine(dataPath, "ExecutablePath.txt"), Environment.ProcessPath, new System.Text.UTF8Encoding(false));
				}
				catch (Exception ex)
				{
					App.Logger.LogDebug(ex, "Failed to refresh standalone Files.App.Launcher.");
				}
			});
		}

		public Task DownloadMandatoryUpdatesAsync()
			=> IsForceUpdate && IsUpdateAvailable ? DownloadUpdatesAsync() : Task.CompletedTask;

		public async Task DownloadUpdatesAsync()
		{
			if (!IsUpdateAvailable)
				await CheckForUpdatesInternalAsync(force: true);

			await MainWindow.Instance.DispatcherQueue.EnqueueOrInvokeAsync(async () =>
			{
				if (MainWindow.Instance.Content?.XamlRoot is not { } xamlRoot)
				{
					await OpenDownloadTargetAsync();
					return;
				}

				if (!IsUpdateAvailable)
				{
					var upToDateDialog = new ContentDialog
					{
						XamlRoot = xamlRoot,
						Title = "已是最新版本",
						Content = $"当前 Files Max 版本（v{GetCurrentVersionText()}）已是最新版本。",
						CloseButtonText = "确定",
						DefaultButton = ContentDialogButton.Close,
					};
					await upToDateDialog.TryShowAsync();
					return;
				}

				var bodyText = string.IsNullOrWhiteSpace(LatestChangelog)
					? "检测到新版本可供下载更新。"
					: LatestChangelog.Trim();

				var scrollViewer = new ScrollViewer
				{
					MaxHeight = 280,
					Content = new TextBlock
					{
						Text = bodyText,
						TextWrapping = TextWrapping.Wrap,
						IsTextSelectionEnabled = true,
					},
				};

				var dialog = new ContentDialog
				{
					XamlRoot = xamlRoot,
					Title = $"发现新版本 v{LatestVersion}",
					Content = scrollViewer,
					PrimaryButtonText = "下载更新包",
					SecondaryButtonText = "前往发布页",
					CloseButtonText = IsForceUpdate ? null : "稍后再说",
					DefaultButton = ContentDialogButton.Primary,
				};

				var result = await dialog.TryShowAsync();
				if (result == ContentDialogResult.Primary)
					await OpenDownloadTargetAsync();
				else if (result == ContentDialogResult.Secondary)
					await Launcher.LaunchUriAsync(new Uri(Constants.ExternalUrl.GitHubReleasesUrl));
			});
		}

		public async Task<IReadOnlyList<UpdateChangelogItem>> FetchChangelogAsync(int page = 1, int pageSize = 30)
		{
			if (!HasChangelogEndpoint)
				return [];

			try
			{
				var separator = UpdateSecrets.ChangelogUrl.Contains('?') ? "&" : "?";
				var url = $"{UpdateSecrets.ChangelogUrl}{separator}page={page}&page_size={pageSize}&channel={Uri.EscapeDataString(UpdateSecrets.Channel)}";
				using var response = await DirectHttpClient.GetAsync(url);
				if (!response.IsSuccessStatusCode)
					return [];

				var json = await response.Content.ReadAsStringAsync();
				var parsed = JsonSerializer.Deserialize(json, FilesMaxUpdateJsonContext.Default.UpdateChangelogResponse);
				return parsed?.Data?.List ?? [];
			}
			catch (Exception ex)
			{
				App.Logger.LogWarning(ex, "Failed to fetch Files Max changelog.");
				return [];
			}
		}

		private async Task OpenDownloadTargetAsync()
		{
			var targetUrl = DownloadUrl;

			// If using private download endpoint, check if a package file is actually uploaded; otherwise fall back to GitHub Releases.
			if (!string.IsNullOrWhiteSpace(UpdateSecrets.DownloadUrl) &&
				targetUrl.StartsWith(UpdateSecrets.DownloadUrl, StringComparison.OrdinalIgnoreCase))
			{
				try
				{
					using var probeHandler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false };
					using var probeClient = new HttpClient(probeHandler) { Timeout = TimeSpan.FromSeconds(8) };
					using var resp = await probeClient.GetAsync(targetUrl, HttpCompletionOption.ResponseHeadersRead);
					var mediaType = resp.Content.Headers.ContentType?.MediaType;
					if (resp.StatusCode == System.Net.HttpStatusCode.OK &&
						string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase))
					{
						var json = await resp.Content.ReadAsStringAsync();
						if (json.Contains("\"code\":404", StringComparison.OrdinalIgnoreCase))
							targetUrl = Constants.ExternalUrl.GitHubReleasesUrl;
					}
				}
				catch
				{
					// Proceed with targetUrl in browser
				}
			}

			if (Uri.TryCreate(targetUrl, UriKind.Absolute, out var uri))
				await Launcher.LaunchUriAsync(uri);
		}

		private async Task CheckForUpdatesInternalAsync(bool force)
		{
			if (!await _checkLock.WaitAsync(0))
				return;

			try
			{
				if (!force && ShouldSkipAutomaticCheck())
					return;

				await SetUiStateAsync(() =>
				{
					IsChecking = true;
					StatusMessage = "正在检查更新...";
				});

				var result = UpdateSecrets.HasPrivateUpdateApi
					? await CheckViaPrivateApiAsync()
					: await CheckViaGitHubReleasesAsync();

				if (result is null)
				{
					await SetUiStateAsync(() =>
					{
						StatusMessage = "检查更新失败，请稍后重试";
					});
					return;
				}

				AppRuntimeCompat.SetLocalSetting(LastCheckTicksKey, DateTime.UtcNow.Ticks);
				if (result.MinCheckIntervalSeconds > 0)
					AppRuntimeCompat.SetLocalSetting(MinCheckIntervalKey, result.MinCheckIntervalSeconds);

				var currentVersion = GetCurrentSemanticVersion();
				var hasNewer = TryParseSemanticVersion(result.LatestVersion, out var latestVer) &&
					latestVer > currentVersion;

				await SetUiStateAsync(() =>
				{
					LatestVersion = result.LatestVersion;
					LatestChangelog = result.Changelog;
					DownloadUrl = string.IsNullOrWhiteSpace(result.DownloadUrl)
						? Constants.ExternalUrl.GitHubReleasesUrl
						: result.DownloadUrl;
					IsForceUpdate = result.ForceUpdate;
					IsUpdateAvailable = hasNewer;
					StatusMessage = hasNewer
						? $"发现新版本 v{result.LatestVersion}"
						: $"已是最新版本（v{GetCurrentVersionText()}）";
				});
			}
			catch (Exception ex)
			{
				App.Logger.LogWarning(ex, "Update check failed.");
				await SetUiStateAsync(() =>
				{
					StatusMessage = "检查更新失败，请稍后重试";
				});
			}
			finally
			{
				await SetUiStateAsync(() => IsChecking = false);
				_checkLock.Release();
			}
		}

		private static bool ShouldSkipAutomaticCheck()
		{
			var lastTicks = AppRuntimeCompat.GetLocalSetting(LastCheckTicksKey, 0L);
			if (lastTicks <= 0)
				return false;

			var minInterval = AppRuntimeCompat.GetLocalSetting(MinCheckIntervalKey, 3600);
			if (minInterval <= 0)
				minInterval = 3600;

			var elapsed = DateTime.UtcNow - new DateTime(lastTicks, DateTimeKind.Utc);
			return elapsed.TotalSeconds < minInterval;
		}

		private static async Task<UpdateCheckResult?> CheckViaPrivateApiAsync()
		{
			var currentVer = GetCurrentSemanticVersion();
			var versionCode = currentVer.Major * 10000 + currentVer.Minor * 100 + Math.Max(0, currentVer.Build);

			var payload = new PrivateUpdateCheckRequest
			{
				Product = UpdateSecrets.ProductKey,
				AppVersion = GetCurrentVersionText(),
				VersionCode = versionCode,
				InstallId = GetOrCreateInstallId(),
				Channel = UpdateSecrets.Channel,
				Env = new PrivateUpdateEnv
				{
					Os = "Windows",
					OsVersion = Environment.OSVersion.Version.ToString(3),
					Locale = CultureInfo.CurrentUICulture.Name,
				},
			};

			var bodyJson = JsonSerializer.Serialize(payload, FilesMaxUpdateJsonContext.Default.PrivateUpdateCheckRequest);
			using var request = new HttpRequestMessage(HttpMethod.Post, UpdateSecrets.CheckUrl)
			{
				Content = new StringContent(bodyJson, Encoding.UTF8, "application/json"),
			};
			request.Headers.Add("X-Api-Key", UpdateSecrets.ApiKey);

			using var response = await DirectHttpClient.SendAsync(request);
			if (!response.IsSuccessStatusCode)
				return null;

			var responseJson = await response.Content.ReadAsStringAsync();
			var parsed = JsonSerializer.Deserialize(responseJson, FilesMaxUpdateJsonContext.Default.PrivateUpdateCheckResponse);
			var latest = parsed?.Data?.Latest;
			if (parsed?.Data?.Ok != true || latest is null || string.IsNullOrWhiteSpace(latest.Version))
				return null;

			var downloadUrl = !string.IsNullOrWhiteSpace(UpdateSecrets.DownloadUrl)
				? $"{UpdateSecrets.DownloadUrl}?channel={Uri.EscapeDataString(UpdateSecrets.Channel)}"
				: Constants.ExternalUrl.GitHubReleasesUrl;

			return new UpdateCheckResult
			{
				LatestVersion = latest.Version.Trim().TrimStart('v', 'V'),
				Changelog = latest.Changelog ?? string.Empty,
				DownloadUrl = downloadUrl,
				ForceUpdate = latest.ForceUpdate,
				MinCheckIntervalSeconds = parsed.Data.Policy?.MinCheckIntervalSeconds ?? 3600,
			};
		}

		private static async Task<UpdateCheckResult?> CheckViaGitHubReleasesAsync()
		{
			using var response = await PublicHttpClient.GetAsync(GitHubLatestReleaseApi);
			if (!response.IsSuccessStatusCode)
				return null;

			var json = await response.Content.ReadAsStringAsync();
			var release = JsonSerializer.Deserialize(json, FilesMaxUpdateJsonContext.Default.GitHubReleaseResponse);
			if (release is null || string.IsNullOrWhiteSpace(release.TagName))
				return null;

			var versionText = release.TagName.Trim().TrimStart('v', 'V');
			var assetUrl = release.Assets?.FirstOrDefault(a =>
				!string.IsNullOrWhiteSpace(a.BrowserDownloadUrl) &&
				(a.BrowserDownloadUrl.EndsWith(".7z", StringComparison.OrdinalIgnoreCase) ||
				 a.BrowserDownloadUrl.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
				 a.BrowserDownloadUrl.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))?.BrowserDownloadUrl;

			return new UpdateCheckResult
			{
				LatestVersion = versionText,
				Changelog = release.Body ?? string.Empty,
				DownloadUrl = assetUrl ?? release.HtmlUrl ?? Constants.ExternalUrl.GitHubReleasesUrl,
				ForceUpdate = false,
				MinCheckIntervalSeconds = 3600,
			};
		}

		private static string GetOrCreateInstallId()
		{
			var existing = AppRuntimeCompat.GetLocalSetting(InstallIdKey, string.Empty);
			if (!string.IsNullOrWhiteSpace(existing))
				return existing;

			var created = Guid.NewGuid().ToString("N");
			AppRuntimeCompat.SetLocalSetting(InstallIdKey, created);
			return created;
		}

		private static string GetCurrentVersionText()
		{
			var v = AppRuntimeCompat.AppPackageVersion;
			return $"{v.Major}.{v.Minor}.{v.Build}";
		}

		private static Version GetCurrentSemanticVersion()
		{
			var v = AppRuntimeCompat.AppPackageVersion;
			return new Version(v.Major, v.Minor, v.Build, 0);
		}

		private static bool TryParseSemanticVersion(string? raw, out Version parsed)
		{
			parsed = new Version(0, 0, 0, 0);
			if (string.IsNullOrWhiteSpace(raw))
				return false;

			var cleaned = raw.Trim().TrimStart('v', 'V');
			var dashIdx = cleaned.IndexOf('-');
			if (dashIdx > 0)
				cleaned = cleaned[..dashIdx];

			var parts = cleaned.Split('.', StringSplitOptions.RemoveEmptyEntries);
			if (parts.Length < 2)
				return false;

			if (!int.TryParse(parts[0], out var major) || !int.TryParse(parts[1], out var minor))
				return false;

			var build = parts.Length >= 3 && int.TryParse(parts[2], out var b) ? b : 0;
			var rev = parts.Length >= 4 && int.TryParse(parts[3], out var r) ? r : 0;
			parsed = new Version(major, minor, build, rev);
			return true;
		}

		private static Task SetUiStateAsync(Action action)
		{
			var dispatcher = MainWindow.Instance?.DispatcherQueue;
			if (dispatcher is not null)
				return dispatcher.EnqueueOrInvokeAsync(action);

			action();
			return Task.CompletedTask;
		}

		private sealed class UpdateCheckResult
		{
			public string LatestVersion { get; init; } = string.Empty;
			public string Changelog { get; init; } = string.Empty;
			public string DownloadUrl { get; init; } = string.Empty;
			public bool ForceUpdate { get; init; }
			public int MinCheckIntervalSeconds { get; init; } = 3600;
		}
	}

	internal sealed class PrivateUpdateCheckRequest
	{
		[JsonPropertyName("product")]
		public string Product { get; set; } = string.Empty;

		[JsonPropertyName("app_version")]
		public string AppVersion { get; set; } = string.Empty;

		[JsonPropertyName("version_code")]
		public int VersionCode { get; set; }

		[JsonPropertyName("install_id")]
		public string InstallId { get; set; } = string.Empty;

		[JsonPropertyName("channel")]
		public string Channel { get; set; } = "stable";

		[JsonPropertyName("env")]
		public PrivateUpdateEnv Env { get; set; } = new();
	}

	internal sealed class PrivateUpdateEnv
	{
		[JsonPropertyName("os")]
		public string Os { get; set; } = "Windows";

		[JsonPropertyName("os_version")]
		public string OsVersion { get; set; } = string.Empty;

		[JsonPropertyName("locale")]
		public string Locale { get; set; } = "zh-CN";
	}

	internal sealed class PrivateUpdateCheckResponse
	{
		[JsonPropertyName("code")]
		public int Code { get; set; }

		[JsonPropertyName("msg")]
		public string? Msg { get; set; }

		[JsonPropertyName("data")]
		public PrivateUpdateCheckData? Data { get; set; }
	}

	internal sealed class PrivateUpdateCheckData
	{
		[JsonPropertyName("ok")]
		public bool Ok { get; set; }

		[JsonPropertyName("latest")]
		public PrivateUpdateLatest? Latest { get; set; }

		[JsonPropertyName("policy")]
		public PrivateUpdatePolicy? Policy { get; set; }
	}

	internal sealed class PrivateUpdateLatest
	{
		[JsonPropertyName("version")]
		public string? Version { get; set; }

		[JsonPropertyName("version_code")]
		public int VersionCode { get; set; }

		[JsonPropertyName("changelog")]
		public string? Changelog { get; set; }

		[JsonPropertyName("force_update")]
		public bool ForceUpdate { get; set; }
	}

	internal sealed class PrivateUpdatePolicy
	{
		[JsonPropertyName("min_check_interval_seconds")]
		public int MinCheckIntervalSeconds { get; set; }
	}

	public sealed class UpdateChangelogResponse
	{
		[JsonPropertyName("code")]
		public int Code { get; set; }

		[JsonPropertyName("data")]
		public UpdateChangelogData? Data { get; set; }
	}

	public sealed class UpdateChangelogData
	{
		[JsonPropertyName("list")]
		public List<UpdateChangelogItem>? List { get; set; }
	}

	public sealed class UpdateChangelogItem
	{
		[JsonPropertyName("version")]
		public string Version { get; set; } = string.Empty;

		[JsonPropertyName("changelog")]
		public string Changelog { get; set; } = string.Empty;

		[JsonPropertyName("published_at")]
		public string PublishedAt { get; set; } = string.Empty;
	}

	internal sealed class GitHubReleaseResponse
	{
		[JsonPropertyName("tag_name")]
		public string? TagName { get; set; }

		[JsonPropertyName("html_url")]
		public string? HtmlUrl { get; set; }

		[JsonPropertyName("body")]
		public string? Body { get; set; }

		[JsonPropertyName("assets")]
		public List<GitHubReleaseAsset>? Assets { get; set; }
	}

	internal sealed class GitHubReleaseAsset
	{
		[JsonPropertyName("browser_download_url")]
		public string? BrowserDownloadUrl { get; set; }
	}

	[JsonSerializable(typeof(PrivateUpdateCheckRequest))]
	[JsonSerializable(typeof(PrivateUpdateCheckResponse))]
	[JsonSerializable(typeof(UpdateChangelogResponse))]
	[JsonSerializable(typeof(GitHubReleaseResponse))]
	internal partial class FilesMaxUpdateJsonContext : JsonSerializerContext
	{
	}
}
