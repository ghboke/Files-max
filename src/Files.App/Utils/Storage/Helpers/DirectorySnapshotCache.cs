// Copyright (c) Files Community
// Licensed under the MIT License.

using System.IO;
using System.Runtime.InteropServices;
using FileAttributes = System.IO.FileAttributes;

namespace Files.App.Utils.Storage
{
	internal readonly record struct DirectorySnapshotOptions(
		SortOption SortOption,
		string? SortPropertyId,
		SortDirection SortDirection,
		bool SortDirectoriesAlongsideFiles,
		bool SortFilesFirst,
		GroupOption GroupOption,
		bool ShowHiddenItems,
		bool ShowProtectedSystemFiles,
		bool ShowDotFiles,
		bool ShowGitIntegration);

	internal readonly record struct DirectoryFingerprint(int Count, ulong Hash);

	internal sealed class DirectorySnapshot
	{
		public required List<ListedItem> Items { get; init; }
		public required ListedItem? CurrentFolder { get; init; }
		public required DirectoryFingerprint Fingerprint { get; init; }
		public required bool IsNetworkPath { get; init; }
		public required DirectorySnapshotOptions Options { get; init; }
	}

	/// <summary>
	/// Lightweight per-tab LRU snapshot cache for visited directories, enabling instant (0ms)
	/// Back/Forward/Up navigation with background Stale-While-Revalidate (SWR) fingerprint checking.
	/// </summary>
	internal sealed class DirectorySnapshotCache
	{
		private const int MaxCachedDirectories = 20;
		private const int MaxCachedItemsPerDirectory = 12_000;

		private readonly object _gate = new();
		private readonly Dictionary<string, LinkedListNode<(string Key, DirectorySnapshot Value)>> _map = new(StringComparer.OrdinalIgnoreCase);
		private readonly LinkedList<(string Key, DirectorySnapshot Value)> _lru = new();

		private static string NormalizeKey(string path) => path.TrimEnd('\\', '/');

		public bool TryGet(string? path, in DirectorySnapshotOptions options, out DirectorySnapshot snapshot)
		{
			snapshot = null!;
			if (string.IsNullOrWhiteSpace(path))
				return false;

			var key = NormalizeKey(path);
			lock (_gate)
			{
				if (!_map.TryGetValue(key, out var node))
					return false;

				if (!node.Value.Value.Options.Equals(options))
				{
					_lru.Remove(node);
					_map.Remove(key);
					return false;
				}

				_lru.Remove(node);
				_lru.AddFirst(node);
				snapshot = node.Value.Value;
				return true;
			}
		}

		public void Set(string? path, DirectorySnapshot snapshot)
		{
			if (string.IsNullOrWhiteSpace(path) || snapshot.Items.Count > MaxCachedItemsPerDirectory)
				return;

			var key = NormalizeKey(path);
			lock (_gate)
			{
				if (_map.TryGetValue(key, out var existing))
				{
					_lru.Remove(existing);
					_map.Remove(key);
				}

				var node = _lru.AddFirst((key, snapshot));
				_map[key] = node;

				while (_lru.Count > MaxCachedDirectories && _lru.Last is { } oldest)
				{
					_map.Remove(oldest.Value.Key);
					_lru.RemoveLast();
				}
			}
		}

		public void Invalidate(string? path)
		{
			if (string.IsNullOrWhiteSpace(path))
				return;

			var key = NormalizeKey(path);
			lock (_gate)
			{
				if (_map.TryGetValue(key, out var node))
				{
					_lru.Remove(node);
					_map.Remove(key);
				}
			}
		}

		public void Clear()
		{
			lock (_gate)
			{
				_lru.Clear();
				_map.Clear();
			}
		}

		public static DirectoryFingerprint ComputeFingerprint(IReadOnlyList<ListedItem> items)
		{
			ulong xorHash = 0;
			ulong sumHash = 0;
			int count = 0;

			for (int i = 0; i < items.Count; i++)
			{
				var item = items[i];
				if (item is AlternateStreamItem)
					continue;

				var name = !string.IsNullOrEmpty(item.ItemPath)
					? Path.GetFileName(item.ItemPath.TrimEnd('\\', '/'))
					: item.ItemNameRaw;
				var isDir = item.PrimaryItemAttribute == Windows.Storage.StorageItemTypes.Folder && !item.IsArchive;
				var size = isDir ? 0L : item.FileSizeBytes;
				var modifiedUtcTicks = item.ItemDateModifiedReal.UtcTicks;

				var h = HashEntry(name, isDir, size, modifiedUtcTicks);
				xorHash ^= h;
				sumHash += h;
				count++;
			}

			return new DirectoryFingerprint(count, xorHash ^ (sumHash * 0x9E3779B97F4A7C15UL));
		}

		public static bool TryComputeDiskFingerprint(
			string path,
			bool isNetworkPath,
			bool showHidden,
			bool showProtectedSystem,
			bool showDotFiles,
			CancellationToken cancellationToken,
			out DirectoryFingerprint fingerprint)
		{
			fingerprint = default;

			if (!isNetworkPath && FastDirectoryEnumerator.IsEligibleLocalPath(path))
			{
				ulong xorHash = 0;
				ulong sumHash = 0;
				int count = 0;

				var ok = FastDirectoryEnumerator.TryEnumerateBatches(path, batch =>
				{
					for (int i = 0; i < batch.Count; i++)
					{
						var entry = batch[i];
						if (!ShouldInclude(entry.Attributes, entry.Name, showHidden, showProtectedSystem, showDotFiles))
							continue;

						if (entry.LastWriteTimeFileTime < 0 || entry.CreationTimeFileTime < 0)
							continue;

						var isDir = (entry.Attributes & FileAttributes.Directory) == FileAttributes.Directory;
						var size = isDir ? 0L : entry.Size;
						long modifiedUtcTicks;
						try
						{
							modifiedUtcTicks = DateTime.FromFileTimeUtc(entry.LastWriteTimeFileTime).Ticks;
						}
						catch (ArgumentOutOfRangeException)
						{
							continue;
						}

						var h = HashEntry(entry.Name, isDir, size, modifiedUtcTicks);
						xorHash ^= h;
						sumHash += h;
						count++;
					}
				}, cancellationToken);

				if (!ok || cancellationToken.IsCancellationRequested)
					return false;

				fingerprint = new DirectoryFingerprint(count, xorHash ^ (sumHash * 0x9E3779B97F4A7C15UL));
				return true;
			}

			// Network or non-fast-local fallback using FindFirstFileEx
			using var hFile = Win32PInvoke.FindFirstFileExFromAppSafe(
				path.TrimEnd('\\') + "\\*.*",
				Win32PInvoke.FINDEX_INFO_LEVELS.FindExInfoBasic,
				out var findData,
				Win32PInvoke.FINDEX_SEARCH_OPS.FindExSearchNameMatch,
				IntPtr.Zero,
				Win32PInvoke.FIND_FIRST_EX_LARGE_FETCH);

			if (hFile.IsInvalid)
				return false;

			ulong netXor = 0;
			ulong netSum = 0;
			int netCount = 0;
			var rawHandle = hFile.DangerousGetHandle();

			do
			{
				if (cancellationToken.IsCancellationRequested)
					return false;

				var name = findData.cFileName;
				if (name is "." or "..")
					continue;

				var attrs = (FileAttributes)findData.dwFileAttributes;
				if (!ShouldInclude(attrs, name, showHidden, showProtectedSystem, showDotFiles))
					continue;

				long lastWriteRaw = ((long)findData.ftLastWriteTime.dwHighDateTime << 32) | (uint)findData.ftLastWriteTime.dwLowDateTime;
				long creationRaw = ((long)findData.ftCreationTime.dwHighDateTime << 32) | (uint)findData.ftCreationTime.dwLowDateTime;
				if (lastWriteRaw < 0 || creationRaw < 0)
					continue;

				long modifiedUtcTicks;
				try
				{
					modifiedUtcTicks = DateTime.FromFileTimeUtc(lastWriteRaw).Ticks;
				}
				catch (ArgumentOutOfRangeException)
				{
					continue;
				}

				var isDir = (attrs & FileAttributes.Directory) == FileAttributes.Directory;
				var size = isDir ? 0L : findData.GetSize();

				var h = HashEntry(name, isDir, size, modifiedUtcTicks);
				netXor ^= h;
				netSum += h;
				netCount++;
			}
			while (Win32PInvoke.FindNextFile(rawHandle, out findData));

			fingerprint = new DirectoryFingerprint(netCount, netXor ^ (netSum * 0x9E3779B97F4A7C15UL));
			return true;
		}

		private static bool ShouldInclude(FileAttributes attrs, string name, bool showHidden, bool showProtectedSystem, bool showDotFiles)
		{
			var isSystem = (attrs & FileAttributes.System) == FileAttributes.System;
			var isHidden = (attrs & FileAttributes.Hidden) == FileAttributes.Hidden;
			var startWithDot = name.Length > 0 && name[0] == '.';

			return (!isHidden || (showHidden && (!isSystem || showProtectedSystem))) &&
				(!startWithDot || showDotFiles);
		}

		private static ulong HashEntry(string? name, bool isDir, long size, long modifiedUtcTicks)
		{
			ulong h = 14695981039346656037UL;
			if (!string.IsNullOrEmpty(name))
			{
				for (int i = 0; i < name.Length; i++)
				{
					char c = char.ToUpperInvariant(name[i]);
					h ^= c;
					h *= 1099511628211UL;
				}
			}

			h ^= isDir ? 0xFFUL : 0x55UL;
			h *= 1099511628211UL;
			h ^= unchecked((ulong)size);
			h *= 1099511628211UL;
			h ^= unchecked((ulong)modifiedUtcTicks);
			h *= 1099511628211UL;
			return h;
		}
	}
}
