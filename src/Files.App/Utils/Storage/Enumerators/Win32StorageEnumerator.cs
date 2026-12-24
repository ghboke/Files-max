// Copyright (c) Files Community
// Licensed under the MIT License.

using Files.App.Services.SizeProvider;
using Files.Shared.Helpers;
using System.IO;
using Windows.Storage;
using FileAttributes = System.IO.FileAttributes;

namespace Files.App.Utils.Storage
{
	public static class Win32StorageEnumerator
	{
		private static readonly ISizeProvider folderSizeProvider = Ioc.Default.GetRequiredService<ISizeProvider>();
		private static readonly IStorageCacheService fileListCache = Ioc.Default.GetRequiredService<IStorageCacheService>();

		private static readonly string folderTypeTextLocalized = Strings.Folder.GetLocalizedResource();
		private static readonly string fileTypeTextLocalized = Strings.File.GetLocalizedResource();

		private static readonly IIconCacheService iconCacheService = Ioc.Default.GetRequiredService<IIconCacheService>();

		private static bool TryFileTimeToDateTime(long raw, out DateTime result)
		{
			if (raw < 0)
			{
				result = default;
				return false;
			}

			try
			{
				result = DateTime.FromFileTimeUtc(raw);
				return true;
			}
			catch (ArgumentOutOfRangeException)
			{
				result = default;
				return false;
			}
		}

		private static bool TryFileTimeToDateTime(in System.Runtime.InteropServices.ComTypes.FILETIME fileTime, out DateTime result)
		{
			long raw = ((long)fileTime.dwHighDateTime << 32) | (uint)fileTime.dwLowDateTime;
			return TryFileTimeToDateTime(raw, out result);
		}

		public static async Task<(bool Succeeded, List<ListedItem> Remaining)> TryListEntriesFastLocal(
			string path,
			CancellationToken cancellationToken,
			int countLimit,
			uint iconSize,
			Func<List<ListedItem>, Task> intermediateAction,
			CancellationToken folderSizesToken = default)
		{
			if (!FastDirectoryEnumerator.IsEligibleLocalPath(path))
				return (false, []);

			var allBatches = new List<FastDirectoryEntry[]>();
			var ok = FastDirectoryEnumerator.TryEnumerateBatches(path, batch =>
			{
				allBatches.Add(batch.ToArray());
			}, cancellationToken);

			if (!ok)
				return (false, []);

			var sampler = new IntervalSampler(500);
			var firstBatchSampler = new IntervalSampler(25);
			var hasFlushedFirstBatch = false;
			var tempList = new List<ListedItem>();
			var count = 0;

			IUserSettingsService userSettingsService = Ioc.Default.GetRequiredService<IUserSettingsService>();
			bool CalculateFolderSizes = userSettingsService.FoldersSettingsService.CalculateFolderSizes;
			bool showHiddenItems = userSettingsService.FoldersSettingsService.ShowHiddenItems;
			bool showProtectedSystemFiles = userSettingsService.FoldersSettingsService.ShowProtectedSystemFiles;
			bool showDotFiles = userSettingsService.FoldersSettingsService.ShowDotFiles;
			bool areAlternateStreamsVisible = userSettingsService.FoldersSettingsService.AreAlternateStreamsVisible;

			string? repoPath = null;
			var isGitRepo = Ioc.Default.GetRequiredService<IDevToolsSettingsService>().ShowGitIntegration
				&& GitHelpers.IsRepositoryEx(path, out repoPath)
				&& !string.IsNullOrEmpty(await GitHelpers.GetRepositoryHeadName(repoPath));

			foreach (var batch in allBatches)
			{
				foreach (var entry in batch)
				{
					var attrs = entry.Attributes;
					var isSystem = (attrs & FileAttributes.System) == FileAttributes.System;
					var isHidden = (attrs & FileAttributes.Hidden) == FileAttributes.Hidden;
					var startWithDot = entry.Name.StartsWith('.');
					if ((!isHidden ||
						(showHiddenItems &&
							(!isSystem || showProtectedSystemFiles))) &&
						(!startWithDot || showDotFiles))
					{
						var findData = new Win32PInvoke.WIN32_FIND_DATA
						{
							dwFileAttributes = (uint)attrs,
							dwReserved0 = entry.ReparseTag,
							cFileName = entry.Name,
							nFileSizeLow = (uint)(entry.Size & 0xFFFFFFFF),
							nFileSizeHigh = (uint)((ulong)entry.Size >> 32),
							ftCreationTime = new System.Runtime.InteropServices.ComTypes.FILETIME
							{
								dwLowDateTime = unchecked((int)(entry.CreationTimeFileTime & 0xFFFFFFFF)),
								dwHighDateTime = unchecked((int)(entry.CreationTimeFileTime >> 32)),
							},
							ftLastAccessTime = new System.Runtime.InteropServices.ComTypes.FILETIME
							{
								dwLowDateTime = unchecked((int)(entry.LastAccessTimeFileTime & 0xFFFFFFFF)),
								dwHighDateTime = unchecked((int)(entry.LastAccessTimeFileTime >> 32)),
							},
							ftLastWriteTime = new System.Runtime.InteropServices.ComTypes.FILETIME
							{
								dwLowDateTime = unchecked((int)(entry.LastWriteTimeFileTime & 0xFFFFFFFF)),
								dwHighDateTime = unchecked((int)(entry.LastWriteTimeFileTime >> 32)),
							},
						};

						if ((attrs & FileAttributes.Directory) != FileAttributes.Directory)
						{
							var file = await GetFile(findData, path, isGitRepo, cancellationToken, isNetworkPath: false);
							if (file is not null)
							{
								var filePath = file.ItemPath!;
								if (iconCacheService.TryGetCachedIcon(file.FileExtension, false, iconSize, out var cachedFileIcon))
									file.PreloadedIconData = cachedFileIcon;
								tempList.Add(file);
								++count;

								if (areAlternateStreamsVisible)
									tempList.AddRange(EnumAdsForPath(filePath, file));
							}
						}
						else
						{
							var folder = await GetFolder(findData, path, isGitRepo, cancellationToken, isNetworkPath: false);
							if (folder is not null)
							{
								var folderPath = folder.ItemPath!;
								if (iconCacheService.TryGetCachedIcon(null, true, iconSize, out var cachedFolderIcon))
									folder.PreloadedIconData = cachedFolderIcon;
								tempList.Add(folder);
								++count;

								if (areAlternateStreamsVisible)
									tempList.AddRange(EnumAdsForPath(folderPath, folder));

								if (CalculateFolderSizes)
								{
									if (folderSizeProvider.TryGetSize(folderPath, out var size))
									{
										folder.FileSizeBytes = (long)size;
										folder.FileSize = size.ToSizeString();
									}

									_ = folderSizeProvider.UpdateAsync(folderPath, folderSizesToken);
								}
							}
						}
					}

					if (cancellationToken.IsCancellationRequested || count == countLimit)
						return (true, tempList);

					if (intermediateAction is not null &&
						(hasFlushedFirstBatch
							? sampler.CheckNow()
							: tempList.Count > 0 && firstBatchSampler.CheckNow()))
					{
						hasFlushedFirstBatch = true;
						await intermediateAction(tempList);
						tempList.Clear();
					}
				}
			}

			return (true, tempList);
		}

		public static async Task<List<ListedItem>> ListEntries(
			string path,
			Win32PInvoke.SafeFindHandle hFile,
			Win32PInvoke.WIN32_FIND_DATA findData,
			CancellationToken cancellationToken,
			int countLimit,
			uint iconSize,
			Func<List<ListedItem>, Task> intermediateAction,
			CancellationToken folderSizesToken = default,
			bool isNetworkPath = false
		)
		{
			var sampler = new IntervalSampler(500);
			// Intermediate flushes merge in sorted, so an early first paint costs no reshuffle later
			var firstBatchSampler = new IntervalSampler(25);
			var hasFlushedFirstBatch = false;
			var tempList = new List<ListedItem>();
			var count = 0;

			IUserSettingsService userSettingsService = Ioc.Default.GetRequiredService<IUserSettingsService>();
			bool CalculateFolderSizes = !isNetworkPath && userSettingsService.FoldersSettingsService.CalculateFolderSizes;
			bool showHiddenItems = userSettingsService.FoldersSettingsService.ShowHiddenItems;
			bool showProtectedSystemFiles = userSettingsService.FoldersSettingsService.ShowProtectedSystemFiles;
			bool showDotFiles = userSettingsService.FoldersSettingsService.ShowDotFiles;
			bool areAlternateStreamsVisible = !isNetworkPath && userSettingsService.FoldersSettingsService.AreAlternateStreamsVisible;

			// Skip Git repository probing unless explicitly enabled in DevTools (and always skip on network shares)
			string? repoPath = null;
			var isGitRepo = !isNetworkPath
				&& Ioc.Default.GetRequiredService<IDevToolsSettingsService>().ShowGitIntegration
				&& GitHelpers.IsRepositoryEx(path, out repoPath)
				&& !string.IsNullOrEmpty(await GitHelpers.GetRepositoryHeadName(repoPath));
			var rawHandle = hFile.DangerousGetHandle();

			try
			{
				do
				{
					var isSystem = ((FileAttributes)findData.dwFileAttributes & FileAttributes.System) == FileAttributes.System;
					var isHidden = ((FileAttributes)findData.dwFileAttributes & FileAttributes.Hidden) == FileAttributes.Hidden;
					var startWithDot = findData.cFileName.StartsWith('.');
					if ((!isHidden ||
						(showHiddenItems &&
							(!isSystem || showProtectedSystemFiles))) &&
						(!startWithDot || showDotFiles))
					{
						if (((FileAttributes)findData.dwFileAttributes & FileAttributes.Directory) != FileAttributes.Directory)
						{
							var file = await GetFile(findData, path, isGitRepo, cancellationToken, isNetworkPath);
							if (file is not null)
							{
								var filePath = file.ItemPath!;
								if (!isNetworkPath && iconCacheService.TryGetCachedIcon(file.FileExtension, false, iconSize, out var cachedFileIcon))
									file.PreloadedIconData = cachedFileIcon;
								tempList.Add(file);
								++count;

								if (areAlternateStreamsVisible)
									tempList.AddRange(EnumAdsForPath(filePath, file));
							}
						}
						else if (((FileAttributes)findData.dwFileAttributes & FileAttributes.Directory) == FileAttributes.Directory)
						{
							if (findData.cFileName != "." && findData.cFileName != "..")
							{
								var folder = await GetFolder(findData, path, isGitRepo, cancellationToken, isNetworkPath);
								if (folder is not null)
								{
									var folderPath = folder.ItemPath!;
									if (!isNetworkPath && iconCacheService.TryGetCachedIcon(null, true, iconSize, out var cachedFolderIcon))
										folder.PreloadedIconData = cachedFolderIcon;
									tempList.Add(folder);
									++count;

									if (areAlternateStreamsVisible)
										tempList.AddRange(EnumAdsForPath(folderPath, folder));

									if (CalculateFolderSizes)
									{
										if (folderSizeProvider.TryGetSize(folderPath, out var size))
										{
											folder.FileSizeBytes = (long)size;
											folder.FileSize = size.ToSizeString();
										}

										_ = folderSizeProvider.UpdateAsync(folderPath, folderSizesToken);
									}
								}
							}
						}
					}

					if (cancellationToken.IsCancellationRequested || count == countLimit)
						break;

					if (intermediateAction is not null &&
						(hasFlushedFirstBatch
							? sampler.CheckNow()
							: tempList.Count > 0 && firstBatchSampler.CheckNow()))
					{
						hasFlushedFirstBatch = true;
						await intermediateAction(tempList);

						// clear the temporary list every time we do an intermediate action
						tempList.Clear();
					}
				} while (Win32PInvoke.FindNextFile(rawHandle, out findData));
			}
			finally
			{
				hFile.Dispose();
			}

			return tempList;
		}

		private static IEnumerable<ListedItem> EnumAdsForPath(string itemPath, ListedItem main)
		{
			foreach (var ads in Win32Helper.GetAlternateStreams(itemPath))
				yield return GetAlternateStream(ads, main);
		}

		public static ListedItem GetAlternateStream((string Name, long Size) ads, ListedItem main)
		{
			string itemType = Strings.File.GetLocalizedResource();
			string? itemFileExtension = null;

			if (ads.Name.Contains('.'))
			{
				itemFileExtension = Path.GetExtension(ads.Name);
				itemType = itemFileExtension!.Trim('.') + " " + itemType;
			}

			string adsName = ads.Name.Substring(1, ads.Name.Length - 7); // Remove ":" and ":$DATA"

			return new AlternateStreamItem()
			{
				PrimaryItemAttribute = StorageItemTypes.File,
				FileExtension = itemFileExtension,
				FileImage = null,
				LoadFileIcon = false,
				ItemNameRaw = adsName,
				IsHiddenItem = false,
				Opacity = Constants.UI.DimItemOpacity,
				ItemDateModifiedReal = main.ItemDateModifiedReal,
				ItemDateAccessedReal = main.ItemDateAccessedReal,
				ItemDateCreatedReal = main.ItemDateCreatedReal,
				ItemType = itemType,
				ItemPath = $"{main.ItemPath}:{adsName}",
				FileSize = ads.Size.ToSizeString(),
				FileSizeBytes = ads.Size
			};
		}

		public static async Task<ListedItem?> GetFolder(
			Win32PInvoke.WIN32_FIND_DATA findData,
			string pathRoot,
			bool isGitRepo,
			CancellationToken cancellationToken,
			bool isNetworkPath = false
		)
		{
			if (cancellationToken.IsCancellationRequested)
				return null;

			if (!TryFileTimeToDateTime(in findData.ftLastWriteTime, out DateTime itemModifiedDate) ||
				!TryFileTimeToDateTime(in findData.ftCreationTime, out DateTime itemCreatedDate))
			{
				// Invalid date means invalid findData, do not add to list
				return null;
			}

			var itemPath = Path.Combine(pathRoot, findData.cFileName);

			string itemName;
			if (isNetworkPath)
			{
				itemName = findData.cFileName;
			}
			else
			{
				itemName = await fileListCache.GetDisplayName(itemPath, cancellationToken);
				if (string.IsNullOrEmpty(itemName))
				{
					itemName = findData.cFileName;

					// The shell only reads desktop.ini for folders marked ReadOnly or System, and keeps the raw name for junctions
					const FileAttributes desktopIniFlags = FileAttributes.ReadOnly | FileAttributes.System;
					var attributes = (FileAttributes)findData.dwFileAttributes;
					if ((attributes & desktopIniFlags) != 0 && (attributes & FileAttributes.ReparsePoint) == 0)
						itemName = Win32Helper.GetLocalizedName(itemPath) ?? itemName;
				}
			}

			var folderAttrs = (FileAttributes)findData.dwFileAttributes;
			bool isHidden = (folderAttrs & FileAttributes.Hidden) == FileAttributes.Hidden;
			bool hasCustomIconHint = (folderAttrs & (FileAttributes.ReadOnly | FileAttributes.System)) != 0;
			double opacity = 1;

			if (isHidden)
				opacity = Constants.UI.DimItemOpacity;

			if (isGitRepo)
			{
				return new GitItem()
				{
					PrimaryItemAttribute = StorageItemTypes.Folder,
					ItemNameRaw = itemName,
					ItemDateModifiedReal = itemModifiedDate,
					ItemDateCreatedReal = itemCreatedDate,
					ItemType = folderTypeTextLocalized,
					FileImage = null,
					IsHiddenItem = isHidden,
					HasCustomFolderIconHint = hasCustomIconHint,
					Opacity = opacity,
					LoadFileIcon = false,
					ItemPath = itemPath,
					FileSize = null,
					FileSizeBytes = 0,
				};
			}
			else
			{
				return new ListedItem(null)
				{
					PrimaryItemAttribute = StorageItemTypes.Folder,
					ItemNameRaw = itemName,
					ItemDateModifiedReal = itemModifiedDate,
					ItemDateCreatedReal = itemCreatedDate,
					ItemType = folderTypeTextLocalized,
					FileImage = null,
					IsHiddenItem = isHidden,
					HasCustomFolderIconHint = hasCustomIconHint,
					Opacity = opacity,
					LoadFileIcon = false,
					ItemPath = itemPath,
					FileSize = null,
					FileSizeBytes = 0,
				};
			}
		}

		public static async Task<ListedItem?> GetFile(
			Win32PInvoke.WIN32_FIND_DATA findData,
			string pathRoot,
			bool isGitRepo,
			CancellationToken cancellationToken,
			bool isNetworkPath = false
		)
		{
			var itemPath = Path.Combine(pathRoot, findData.cFileName);
			var itemName = findData.cFileName;

			if (!TryFileTimeToDateTime(in findData.ftLastWriteTime, out DateTime itemModifiedDate) ||
				!TryFileTimeToDateTime(in findData.ftCreationTime, out DateTime itemCreatedDate) ||
				!TryFileTimeToDateTime(in findData.ftLastAccessTime, out DateTime itemLastAccessDate))
			{
				// Invalid date means invalid findData, do not add to list
				return null;
			}

			long itemSizeBytes = findData.GetSize();
			var itemSize = itemSizeBytes.ToSizeString();
			string itemType = fileTypeTextLocalized;
			string? itemFileExtension = null;

			if (findData.cFileName.Contains('.'))
			{
				itemFileExtension = Path.GetExtension(itemPath);

				// Resolve the localized type here (cached by extension) so it's correct from the first paint and sorts right
				var localizedType = FileTypesHelper.GetLocalizedTypeName(itemFileExtension);
				itemType = !string.IsNullOrEmpty(localizedType)
					? localizedType
					: itemFileExtension!.Trim('.') + " " + itemType;
			}

			bool itemThumbnailImgVis = false;

			if (cancellationToken.IsCancellationRequested)
				return null;

			bool isHidden = ((FileAttributes)findData.dwFileAttributes & FileAttributes.Hidden) == FileAttributes.Hidden;
			double opacity = isHidden ? Constants.UI.DimItemOpacity : 1;

			// https://learn.microsoft.com/openspecs/windows_protocols/ms-fscc/c8e77b37-3909-4fe6-a4ea-2b9d423b1ee4
			bool isReparsePoint = ((FileAttributes)findData.dwFileAttributes & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint;
			bool isSymlink = isReparsePoint && findData.dwReserved0 == Win32PInvoke.IO_REPARSE_TAG_SYMLINK;

			if (isSymlink)
			{
				var targetPath = isNetworkPath ? string.Empty : Win32Helper.ParseSymLink(itemPath);
				if (isGitRepo)
				{
					return new GitShortcutItem()
					{
						PrimaryItemAttribute = StorageItemTypes.File,
						FileExtension = itemFileExtension,
						IsHiddenItem = isHidden,
						Opacity = opacity,
						FileImage = null,
						LoadFileIcon = itemThumbnailImgVis,
						ItemNameRaw = itemName,
						ItemDateModifiedReal = itemModifiedDate,
						ItemDateAccessedReal = itemLastAccessDate,
						ItemDateCreatedReal = itemCreatedDate,
						ItemType = Strings.Shortcut.GetLocalizedResource(),
						ItemPath = itemPath,
						FileSize = itemSize,
						FileSizeBytes = itemSizeBytes,
						TargetPath = targetPath,
						IsSymLink = true,
					};
				}
				else
				{
					return new ShortcutItem(null)
					{
						PrimaryItemAttribute = StorageItemTypes.File,
						FileExtension = itemFileExtension,
						IsHiddenItem = isHidden,
						Opacity = opacity,
						FileImage = null,
						LoadFileIcon = itemThumbnailImgVis,
						ItemNameRaw = itemName,
						ItemDateModifiedReal = itemModifiedDate,
						ItemDateAccessedReal = itemLastAccessDate,
						ItemDateCreatedReal = itemCreatedDate,
						ItemType = Strings.Shortcut.GetLocalizedResource(),
						ItemPath = itemPath,
						FileSize = itemSize,
						FileSizeBytes = itemSizeBytes,
						TargetPath = targetPath,
						IsSymLink = true
					};
				}
			}
			else if (FileExtensionHelpers.IsShortcutOrUrlFile(findData.cFileName))
			{
				var isUrl = FileExtensionHelpers.IsWebLinkFile(findData.cFileName);

				// Listing only needs the data stored in the link file; resolving the target
				// can block on moved or unreachable targets and is done when the item is opened.
				// On network shares, avoid opening every .lnk/.url file over SMB during enumeration.
				var shInfo = isNetworkPath
					? new ShellLinkItem() { TargetPath = string.Empty }
					: await FileOperationsHelpers.ParseLinkAsync(itemPath, resolveTarget: false) ?? new ShellLinkItem() { TargetPath = string.Empty };

				if (isGitRepo)
				{
					return new GitShortcutItem()
					{
						PrimaryItemAttribute = shInfo.IsFolder ? StorageItemTypes.Folder : StorageItemTypes.File,
						FileExtension = itemFileExtension,
						IsHiddenItem = isHidden,
						Opacity = opacity,
						FileImage = null,
						LoadFileIcon = !shInfo.IsFolder && itemThumbnailImgVis,
						ItemNameRaw = itemName,
						ItemDateModifiedReal = itemModifiedDate,
						ItemDateAccessedReal = itemLastAccessDate,
						ItemDateCreatedReal = itemCreatedDate,
						ItemType = isUrl ? Strings.ShortcutWebLinkFileType.GetLocalizedResource() : Strings.Shortcut.GetLocalizedResource(),
						ItemPath = itemPath,
						FileSize = itemSize,
						FileSizeBytes = itemSizeBytes,
						TargetPath = shInfo.TargetPath,
						Arguments = shInfo.Arguments,
						WorkingDirectory = shInfo.WorkingDirectory,
						RunAsAdmin = shInfo.RunAsAdmin,
						ShowWindowCommand = shInfo.ShowWindowCommand,
						IsUrl = isUrl,
					};
				}
				else
				{
					return new ShortcutItem(null)
					{
						PrimaryItemAttribute = shInfo.IsFolder ? StorageItemTypes.Folder : StorageItemTypes.File,
						FileExtension = itemFileExtension,
						IsHiddenItem = isHidden,
						Opacity = opacity,
						FileImage = null,
						LoadFileIcon = !shInfo.IsFolder && itemThumbnailImgVis,
						ItemNameRaw = itemName,
						ItemDateModifiedReal = itemModifiedDate,
						ItemDateAccessedReal = itemLastAccessDate,
						ItemDateCreatedReal = itemCreatedDate,
						ItemType = isUrl ? Strings.ShortcutWebLinkFileType.GetLocalizedResource() : Strings.Shortcut.GetLocalizedResource(),
						ItemPath = itemPath,
						FileSize = itemSize,
						FileSizeBytes = itemSizeBytes,
						TargetPath = shInfo.TargetPath,
						Arguments = shInfo.Arguments,
						WorkingDirectory = shInfo.WorkingDirectory,
						RunAsAdmin = shInfo.RunAsAdmin,
						ShowWindowCommand = shInfo.ShowWindowCommand,
						IsUrl = isUrl,
					};
				}
			}
			else if (App.LibraryManager.TryGetLibrary(itemPath, out var library))
			{
				return new LibraryItem(library)
				{
					Opacity = opacity,
					ItemDateModifiedReal = itemModifiedDate,
					ItemDateCreatedReal = itemCreatedDate,
				};
			}
			else
			{
				// On network shares, avoid FindExecutableW remote file probes during directory listing
				if (FileExtensionHelpers.IsBrowsableZipFile(itemName, out _) && (isNetworkPath || await ZipStorageFolder.CheckDefaultZipApp(itemPath)))
				{
					return new ZipItem(null)
					{
						PrimaryItemAttribute = StorageItemTypes.Folder, // Treat zip files as folders
						FileExtension = itemFileExtension,
						FileImage = null,
						LoadFileIcon = itemThumbnailImgVis,
						ItemNameRaw = itemName,
						IsHiddenItem = isHidden,
						Opacity = opacity,
						ItemDateModifiedReal = itemModifiedDate,
						ItemDateAccessedReal = itemLastAccessDate,
						ItemDateCreatedReal = itemCreatedDate,
						ItemType = itemType,
						ItemPath = itemPath,
						FileSize = itemSize,
						FileSizeBytes = itemSizeBytes
					};
				}
				else if (isGitRepo)
				{
					return new GitItem()
					{
						PrimaryItemAttribute = StorageItemTypes.File,
						FileExtension = itemFileExtension,
						FileImage = null,
						LoadFileIcon = itemThumbnailImgVis,
						ItemNameRaw = itemName,
						IsHiddenItem = isHidden,
						Opacity = opacity,
						ItemDateModifiedReal = itemModifiedDate,
						ItemDateAccessedReal = itemLastAccessDate,
						ItemDateCreatedReal = itemCreatedDate,
						ItemType = itemType,
						ItemPath = itemPath,
						FileSize = itemSize,
						FileSizeBytes = itemSizeBytes
					};
				}
				else
				{
					return new ListedItem(null)
					{
						PrimaryItemAttribute = StorageItemTypes.File,
						FileExtension = itemFileExtension,
						FileImage = null,
						LoadFileIcon = itemThumbnailImgVis,
						ItemNameRaw = itemName,
						IsHiddenItem = isHidden,
						Opacity = opacity,
						ItemDateModifiedReal = itemModifiedDate,
						ItemDateAccessedReal = itemLastAccessDate,
						ItemDateCreatedReal = itemCreatedDate,
						ItemType = itemType,
						ItemPath = itemPath,
						FileSize = itemSize,
						FileSizeBytes = itemSizeBytes
					};
				}
			}
		}
	}
}
