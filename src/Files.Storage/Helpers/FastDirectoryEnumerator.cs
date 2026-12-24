// Copyright (c) Files Community
// Licensed under the MIT License.

using System.Buffers;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;

namespace Files.Storage
{
	public readonly record struct FastDirectoryEntry(
		string Name,
		FileAttributes Attributes,
		long Size,
		long CreationTimeFileTime,
		long LastAccessTimeFileTime,
		long LastWriteTimeFileTime,
		uint ReparseTag);

	/// <summary>
	/// Reads local directory entries in 64 KB kernel batches via GetFileInformationByHandleEx(FileFullDirectoryInfo),
	/// eliminating per-entry FindNextFile kernel transitions on local drives.
	/// </summary>
	public static class FastDirectoryEnumerator
	{
		private const int BufferSize = 64 * 1024;
		private const uint FILE_LIST_DIRECTORY = 0x0001;

		public static bool IsEligibleLocalPath(string path)
		{
			return path.Length >= 3
				&& char.IsAsciiLetter(path[0])
				&& path[1] == ':'
				&& path[2] == '\\';
		}

		public static unsafe bool TryEnumerateBatches(
			string directoryPath,
			Action<List<FastDirectoryEntry>> onBatch,
			CancellationToken cancellationToken)
		{
			if (!IsEligibleLocalPath(directoryPath))
				return false;

			var openPath = directoryPath.EndsWith('\\') ? directoryPath : directoryPath + "\\";
			using var handle = PInvoke.CreateFile(
				openPath,
				FILE_LIST_DIRECTORY,
				FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE,
				null,
				FILE_CREATION_DISPOSITION.OPEN_EXISTING,
				FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS,
				null);

			if (handle.IsInvalid)
				return false;

			var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
			var batch = new List<FastDirectoryEntry>(512);
			try
			{
				var infoClass = FILE_INFO_BY_HANDLE_CLASS.FileFullDirectoryRestartInfo;
				var readAnyBatch = false;

				var rawHandle = new HANDLE(handle.DangerousGetHandle());
				fixed (byte* pBuf = buffer)
				{
					while (!cancellationToken.IsCancellationRequested)
					{
						var ok = PInvoke.GetFileInformationByHandleEx(rawHandle, infoClass, pBuf, (uint)BufferSize);
						if (!ok)
						{
							var err = (WIN32_ERROR)Marshal.GetLastWin32Error();
							if (err == WIN32_ERROR.ERROR_NO_MORE_FILES)
								return true;

							return readAnyBatch;
						}

						readAnyBatch = true;
						infoClass = FILE_INFO_BY_HANDLE_CLASS.FileFullDirectoryInfo;
						batch.Clear();

						int offset = 0;
						while (true)
						{
							var entry = (FILE_FULL_DIR_INFO*)(pBuf + offset);
							int nameChars = (int)(entry->FileNameLength / sizeof(char));
							if (nameChars > 0)
							{
								var nameSpan = new ReadOnlySpan<char>(Unsafe.AsPointer(ref entry->FileName.e0), nameChars);
								if (!(nameSpan.Length == 1 && nameSpan[0] == '.') &&
									!(nameSpan.Length == 2 && nameSpan[0] == '.' && nameSpan[1] == '.'))
								{
									batch.Add(new FastDirectoryEntry(
										new string(nameSpan),
										(FileAttributes)entry->FileAttributes,
										entry->EndOfFile,
										entry->CreationTime,
										entry->LastAccessTime,
										entry->LastWriteTime,
										entry->EaSize));
								}
							}

							if (entry->NextEntryOffset == 0)
								break;

							offset += (int)entry->NextEntryOffset;
						}

						if (batch.Count > 0)
							onBatch(batch);
					}
				}

				GC.KeepAlive(handle);
				return true;
			}
			finally
			{
				ArrayPool<byte>.Shared.Return(buffer);
			}
		}
	}
}
