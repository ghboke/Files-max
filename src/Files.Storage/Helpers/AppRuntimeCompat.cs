// Copyright (c) Files Community
// Licensed under the MIT License.

using System.IO;
using System.Reflection;
using System.Text.Json;
using Windows.ApplicationModel;
using Windows.Storage;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace Files.Storage
{
	/// <summary>
	/// Provides runtime compatibility helpers for both packaged (MSIX) and unpackaged standalone desktop builds.
	/// When running unpackaged, application state is stored under %LOCALAPPDATA%\FilesMax\.
	/// </summary>
	public static class AppRuntimeCompat
	{
		private const string UnpackagedFolderName = "FilesMax";
		private const string UnpackagedPackageName = "FilesMax";
		private const string UnpackagedPackageFamilyName = "FilesMax_Standalone";
		private const string UnpackagedDisplayName = "Files Max";

		private static readonly Lock _settingsLock = new();
		private static Dictionary<string, object?>? _unpackagedSettings;

		public static bool IsPackaged { get; } = DetectIsPackaged();

		public static string DataRootPath { get; } = Path.Combine(
			Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
			UnpackagedFolderName);

		public static string InstalledPath => IsPackaged
			? Package.Current.InstalledPath
			: AppContext.BaseDirectory.TrimEnd('\\', '/');

		public static string PackageName => IsPackaged
			? Package.Current.Id.Name
			: UnpackagedPackageName;

		public static string PackageFamilyName => IsPackaged
			? Package.Current.Id.FamilyName
			: UnpackagedPackageFamilyName;

		public static string DisplayName => IsPackaged
			? Package.Current.DisplayName
			: UnpackagedDisplayName;

		public static string PublisherId => IsPackaged
			? Package.Current.Id.PublisherId
			: string.Empty;

		public static PackageVersion AppPackageVersion
		{
			get
			{
				if (IsPackaged)
					return Package.Current.Id.Version;

				var version = Assembly.GetEntryAssembly()?.GetName().Version;
				if (version is null || (version.Major == 0 && version.Minor == 0 && version.Build <= 0))
					return new PackageVersion { Major = 4, Minor = 4, Build = 2, Revision = 0 };

				return new PackageVersion
				{
					Major = (ushort)Math.Clamp(version.Major, 0, ushort.MaxValue),
					Minor = (ushort)Math.Clamp(version.Minor, 0, ushort.MaxValue),
					Build = (ushort)Math.Clamp(Math.Max(0, version.Build), 0, ushort.MaxValue),
					Revision = (ushort)Math.Clamp(Math.Max(0, version.Revision), 0, ushort.MaxValue),
				};
			}
		}

		public static Version AppVersion
		{
			get
			{
				var v = AppPackageVersion;
				return new Version(v.Major, v.Minor, v.Build, v.Revision);
			}
		}

		public static string LocalFolderPath => IsPackaged
			? ApplicationData.Current.LocalFolder.Path
			: EnsureDirectory(Path.Combine(DataRootPath, "LocalState"));

		public static string RoamingFolderPath => IsPackaged
			? ApplicationData.Current.RoamingFolder.Path
			: EnsureDirectory(Path.Combine(DataRootPath, "RoamingState"));

		public static string TemporaryFolderPath => IsPackaged
			? ApplicationData.Current.TemporaryFolder.Path
			: EnsureDirectory(Path.Combine(DataRootPath, "TempState"));

		public static string LocalCacheFolderPath => IsPackaged
			? ApplicationData.Current.LocalCacheFolder.Path
			: EnsureDirectory(Path.Combine(DataRootPath, "LocalCache"));

		private static string LocalSettingsFilePath => Path.Combine(EnsureDirectory(DataRootPath), "LocalSettings.json");

		public static Task<StorageFolder> GetLocalFolderAsync() => IsPackaged
			? Task.FromResult(ApplicationData.Current.LocalFolder)
			: StorageFolder.GetFolderFromPathAsync(LocalFolderPath).AsTask();

		public static Task<StorageFolder> GetRoamingFolderAsync() => IsPackaged
			? Task.FromResult(ApplicationData.Current.RoamingFolder)
			: StorageFolder.GetFolderFromPathAsync(RoamingFolderPath).AsTask();

		public static Task<StorageFolder> GetLocalCacheFolderAsync() => IsPackaged
			? Task.FromResult(ApplicationData.Current.LocalCacheFolder)
			: StorageFolder.GetFolderFromPathAsync(LocalCacheFolderPath).AsTask();

		public static string ResolveAppUriPath(string uri)
		{
			if (string.IsNullOrWhiteSpace(uri))
				return uri;

			if (uri.StartsWith("ms-appx:///", StringComparison.OrdinalIgnoreCase))
			{
				var relative = Uri.UnescapeDataString(uri["ms-appx:///".Length..]).Replace('/', '\\').TrimStart('\\');
				return Path.Combine(InstalledPath, relative);
			}

			if (uri.StartsWith("ms-appdata:///local/", StringComparison.OrdinalIgnoreCase))
			{
				var relative = Uri.UnescapeDataString(uri["ms-appdata:///local/".Length..]).Replace('/', '\\').TrimStart('\\');
				return Path.Combine(LocalFolderPath, relative);
			}

			if (uri.StartsWith("ms-appdata:///roaming/", StringComparison.OrdinalIgnoreCase))
			{
				var relative = Uri.UnescapeDataString(uri["ms-appdata:///roaming/".Length..]).Replace('/', '\\').TrimStart('\\');
				return Path.Combine(RoamingFolderPath, relative);
			}

			if (uri.StartsWith("ms-appdata:///temp/", StringComparison.OrdinalIgnoreCase))
			{
				var relative = Uri.UnescapeDataString(uri["ms-appdata:///temp/".Length..]).Replace('/', '\\').TrimStart('\\');
				return Path.Combine(TemporaryFolderPath, relative);
			}

			if (uri.StartsWith("ms-appdata:///localcache/", StringComparison.OrdinalIgnoreCase))
			{
				var relative = Uri.UnescapeDataString(uri["ms-appdata:///localcache/".Length..]).Replace('/', '\\').TrimStart('\\');
				return Path.Combine(LocalCacheFolderPath, relative);
			}

			return uri;
		}

		public static Task<StorageFile> GetFileFromAppUriAsync(Uri uri) => IsPackaged
			? StorageFile.GetFileFromApplicationUriAsync(uri).AsTask()
			: StorageFile.GetFileFromPathAsync(ResolveAppUriPath(uri.AbsoluteUri)).AsTask();

		public static bool TryGetLocalSetting(string key, out object? value)
		{
			if (IsPackaged)
				return ApplicationData.Current.LocalSettings.Values.TryGetValue(key, out value);

			lock (_settingsLock)
			{
				var dict = LoadUnpackagedSettingsLocked();
				return dict.TryGetValue(key, out value);
			}
		}

		public static T GetLocalSetting<T>(string key, T defaultValue)
		{
			if (TryGetLocalSetting(key, out var raw) && raw is T typed)
				return typed;

			if (raw is not null && typeof(T) == typeof(double) && raw is int i)
				return (T)(object)(double)i;
			if (raw is not null && typeof(T) == typeof(double) && raw is long l)
				return (T)(object)(double)l;
			if (raw is not null && typeof(T) == typeof(long) && raw is int i2)
				return (T)(object)(long)i2;

			return defaultValue;
		}

		public static bool ContainsLocalSetting(string key)
		{
			if (IsPackaged)
				return ApplicationData.Current.LocalSettings.Values.ContainsKey(key);

			lock (_settingsLock)
			{
				var dict = LoadUnpackagedSettingsLocked();
				return dict.ContainsKey(key);
			}
		}

		public static void SetLocalSetting(string key, object? value)
		{
			if (IsPackaged)
			{
				if (value is null)
					ApplicationData.Current.LocalSettings.Values.Remove(key);
				else
					ApplicationData.Current.LocalSettings.Values[key] = value;
				return;
			}

			lock (_settingsLock)
			{
				var dict = LoadUnpackagedSettingsLocked();
				if (value is null)
					dict.Remove(key);
				else
					dict[key] = value;
				SaveUnpackagedSettingsLocked(dict);
			}
		}

		public static void RemoveLocalSetting(string key)
		{
			if (IsPackaged)
			{
				ApplicationData.Current.LocalSettings.Values.Remove(key);
				return;
			}

			lock (_settingsLock)
			{
				var dict = LoadUnpackagedSettingsLocked();
				if (dict.Remove(key))
					SaveUnpackagedSettingsLocked(dict);
			}
		}

		private static unsafe bool DetectIsPackaged()
		{
			uint length = 0;
			var result = PInvoke.GetCurrentPackageFullName(ref length, default);
			return result != WIN32_ERROR.APPMODEL_ERROR_NO_PACKAGE;
		}

		private static string EnsureDirectory(string path)
		{
			Directory.CreateDirectory(path);
			return path;
		}

		private static Dictionary<string, object?> LoadUnpackagedSettingsLocked()
		{
			if (_unpackagedSettings is not null)
				return _unpackagedSettings;

			var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
			try
			{
				var filePath = LocalSettingsFilePath;
				if (File.Exists(filePath))
				{
					using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
					if (stream.Length > 0)
					{
						using var doc = JsonDocument.Parse(stream);
						if (doc.RootElement.ValueKind == JsonValueKind.Object)
						{
							foreach (var prop in doc.RootElement.EnumerateObject())
								dict[prop.Name] = DeserializeValue(prop.Value);
						}
					}
				}
			}
			catch
			{
				// Ignore corrupt or unreadable local settings file
			}

			_unpackagedSettings = dict;
			return dict;
		}

		private static object? DeserializeValue(JsonElement element)
		{
			return element.ValueKind switch
			{
				JsonValueKind.String => element.GetString(),
				JsonValueKind.True => true,
				JsonValueKind.False => false,
				JsonValueKind.Number => element.TryGetInt32(out var i)
					? i
					: element.TryGetInt64(out var l)
						? l
						: element.GetDouble(),
				JsonValueKind.Array => element.EnumerateArray().Select(e => e.GetString() ?? string.Empty).ToArray(),
				_ => null,
			};
		}

		private static void SaveUnpackagedSettingsLocked(Dictionary<string, object?> dict)
		{
			try
			{
				var filePath = LocalSettingsFilePath;
				var tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
				try
				{
					using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
					using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
					{
						writer.WriteStartObject();
						foreach (var pair in dict)
						{
							writer.WritePropertyName(pair.Key);
							switch (pair.Value)
							{
								case string s:
									writer.WriteStringValue(s);
									break;
								case bool b:
									writer.WriteBooleanValue(b);
									break;
								case int i:
									writer.WriteNumberValue(i);
									break;
								case long l:
									writer.WriteNumberValue(l);
									break;
								case double d:
									writer.WriteNumberValue(d);
									break;
								case float f:
									writer.WriteNumberValue(f);
									break;
								case string[] arr:
									writer.WriteStartArray();
									foreach (var item in arr)
										writer.WriteStringValue(item);
									writer.WriteEndArray();
									break;
								case null:
									writer.WriteNullValue();
									break;
								default:
									writer.WriteStringValue(pair.Value.ToString());
									break;
							}
						}
						writer.WriteEndObject();
					}

					File.Move(tempPath, filePath, overwrite: true);
				}
				finally
				{
					if (File.Exists(tempPath))
						File.Delete(tempPath);
				}
			}
			catch
			{
				// Ignore persistence errors to match ApplicationDataContainer safety
			}
		}
	}
}
