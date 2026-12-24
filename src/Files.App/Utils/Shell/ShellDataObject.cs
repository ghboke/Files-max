// Copyright (c) Files Community
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.Com;
using Windows.Win32.System.Memory;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.Shell.Common;

namespace Files.App.Utils.Shell
{
	/// <summary>
	/// Creates and reads Shell data objects used by clipboard and drag-and-drop operations.
	/// </summary>
	public static unsafe class ShellDataObject
	{
		private const ushort CfHDrop = 15;
		private const int ClipboardRetryCount = 10;
		private const int ClipboardRetryDelay = 100;
		internal const string ShellIdListArrayFormat = "Shell IDList Array";
		private const string PreferredDropEffectFormat = "Preferred DropEffect";
		private const string FileGroupDescriptorFormat = "FileGroupDescriptorW";
		private const string FileContentsFormat = "FileContents";

		public readonly record struct FileDescriptor(string Name, FILE_FLAGS_AND_ATTRIBUTES Attributes);

		/// <summary>Creates a Shell data object for the supplied items.</summary>
		public static IDataObject Create(IReadOnlyList<ShellItem> items)
		{
			ArgumentOutOfRangeException.ThrowIfZero(items.Count);
			using ShellItem? commonParent = GetCommonParent(items);
			ITEMIDLIST* parentPidl;
			if (commonParent is not null)
			{
				PInvoke.SHGetIDListFromObject(commonParent.IShellItem, out parentPidl).ThrowOnFailure();
			}
			else
			{
				PInvoke.SHGetDesktopFolder(out IShellFolder? desktop).ThrowOnFailure();
				PInvoke.SHGetIDListFromObject(desktop!, out parentPidl).ThrowOnFailure();
			}

			ITEMIDLIST** itemPidls = null;
			ITEMIDLIST** dataObjectPidls = null;
			try
			{
				itemPidls = (ITEMIDLIST**)NativeMemory.AllocZeroed((nuint)items.Count, (nuint)sizeof(ITEMIDLIST*));
				dataObjectPidls = (ITEMIDLIST**)NativeMemory.AllocZeroed((nuint)items.Count, (nuint)sizeof(ITEMIDLIST*));
				for (int index = 0; index < items.Count; index++)
				{
					PInvoke.SHGetIDListFromObject(items[index].IShellItem, out itemPidls[index]).ThrowOnFailure();
					// SHCreateDataObject expects single child PIDLs when the items share a parent.
					dataObjectPidls[index] = commonParent is null ? itemPidls[index] : PInvoke.ILFindLastID(itemPidls[index]);
				}

				Guid interfaceId = typeof(IDataObject).GUID;
				PInvoke.SHCreateDataObject(parentPidl, (uint)items.Count, dataObjectPidls, null!, &interfaceId, out object dataObject).ThrowOnFailure();
				return (IDataObject)dataObject;
			}
			finally
			{
				if (itemPidls is not null)
				{
					for (int index = 0; index < items.Count; index++)
						PInvoke.CoTaskMemFree(itemPidls[index]);
				}
				NativeMemory.Free(dataObjectPidls);
				NativeMemory.Free(itemPidls);
				PInvoke.CoTaskMemFree(parentPidl);
			}
		}

		/// <summary>Places file system paths on the clipboard with the specified preferred drop effect.</summary>
		public static void SetClipboard(IReadOnlyList<string> paths, uint preferredDropEffect)
		{
			var items = new List<ShellItem>(paths.Count);
			try
			{
				foreach (string path in paths)
					items.Add(new(path));

				IDataObject dataObject = Create(items);
				SetFileDropList(dataObject, paths);
				SetData(dataObject, PreferredDropEffectFormat, preferredDropEffect);
				SetClipboard(dataObject);
			}
			finally
			{
				foreach (ShellItem item in items)
					item.Dispose();
			}
		}

		/// <summary>Starts a native Win32 Shell drag-and-drop operation for the supplied file system paths.</summary>
		public static uint DoFileDragDrop(HWND ownerHwnd, IReadOnlyList<string> paths)
		{
			if (paths.Count == 0)
				return 0;

			var items = new List<ShellItem>(paths.Count);
			try
			{
				foreach (string path in paths)
				{
					try
					{
						items.Add(new(path));
					}
					catch
					{
					}
				}

				if (items.Count == 0)
					return 0;

				IDataObject dataObject = Create(items);
				var hdropFormat = new FORMATETC
				{
					cfFormat = CfHDrop,
					dwAspect = (uint)DVASPECT.DVASPECT_CONTENT,
					lindex = -1,
					tymed = (uint)TYMED.TYMED_HGLOBAL,
				};
				if (dataObject.QueryGetData(hdropFormat).Failed)
				{
					try
					{
						SetFileDropList(dataObject, paths);
					}
					catch
					{
					}
				}

				// WinUI 3 STA calls RoInitialize, not OleInitialize; OLE drag-drop requires OleInitialize on this thread.
				var oleHr = PInvoke.OleInitialize(null);
				var imgStatus = AttachDragImage(dataObject, paths);
				CancelWindowPointerTree(ownerHwnd);
				PInvoke.ReleaseCapture();

				short lbtnSync = PInvoke.GetKeyState(0x01 /* VK_LBUTTON */);
				short lbtnAsync = PInvoke.GetAsyncKeyState(0x01 /* VK_LBUTTON */);
				bool mouseInPointer = PInvoke.IsMouseInPointerEnabled();
				uint uiThreadId = PInvoke.GetCurrentThreadId();
				var dropSource = new ElevatedDropSource();
				var sw = System.Diagnostics.Stopwatch.StartNew();

				int fedMoves = 0;
				int fedUps = 0;
				nint lastCaptureHwnd = 0;
				using var feederCts = new CancellationTokenSource();
				var feederTask = Task.Run(() =>
				{
					const uint WM_MOUSEMOVE = 0x0200;
					const uint WM_LBUTTONUP = 0x0202;
					const uint WM_KEYDOWN = 0x0100;
					const int VK_LBUTTON = 0x01;
					const int VK_SHIFT = 0x10;
					const int VK_CONTROL = 0x11;
					const int VK_ESCAPE = 0x1B;

					Thread.Sleep(8);
					bool sentInitial = false;
					System.Drawing.Point lastPt = default;
					nuint lastWParam = 0;

					while (!feederCts.IsCancellationRequested)
					{
						var gui = new Windows.Win32.UI.WindowsAndMessaging.GUITHREADINFO
						{
							cbSize = (uint)sizeof(Windows.Win32.UI.WindowsAndMessaging.GUITHREADINFO),
						};
						HWND target = HWND.Null;
						if (PInvoke.GetGUIThreadInfo(uiThreadId, ref gui) && !gui.hwndCapture.IsNull)
						{
							target = gui.hwndCapture;
							lastCaptureHwnd = (nint)target.Value;
						}

						PInvoke.GetCursorPos(out var pt);
						bool lbtn = (PInvoke.GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
						bool ctrl = (PInvoke.GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;
						bool shift = (PInvoke.GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
						bool esc = (PInvoke.GetAsyncKeyState(VK_ESCAPE) & 0x8000) != 0;

						nuint wParam = (lbtn ? 0x0001u : 0u) | (shift ? 0x0004u : 0u) | (ctrl ? 0x0008u : 0u);
						nint lParam = ((pt.Y & 0xFFFF) << 16) | (pt.X & 0xFFFF);

						if (esc)
						{
							if (!target.IsNull)
								PInvoke.PostMessage(target, WM_KEYDOWN, new WPARAM(VK_ESCAPE), default);
							else
								PInvoke.PostThreadMessage(uiThreadId, WM_KEYDOWN, new WPARAM(VK_ESCAPE), default);
							Thread.Sleep(16);
							continue;
						}

						if (!lbtn)
						{
							if (!target.IsNull)
								PInvoke.PostMessage(target, WM_LBUTTONUP, default, new LPARAM(lParam));
							else
								PInvoke.PostThreadMessage(uiThreadId, WM_LBUTTONUP, default, new LPARAM(lParam));
							fedUps++;
							Thread.Sleep(16);
							continue;
						}

						if (!sentInitial || pt.X != lastPt.X || pt.Y != lastPt.Y || wParam != lastWParam)
						{
							if (!target.IsNull)
								PInvoke.PostMessage(target, WM_MOUSEMOVE, new WPARAM(wParam), new LPARAM(lParam));
							else
								PInvoke.PostThreadMessage(uiThreadId, WM_MOUSEMOVE, new WPARAM(wParam), new LPARAM(lParam));
							sentInitial = true;
							lastPt = pt;
							lastWParam = wParam;
							fedMoves++;
						}

						Thread.Sleep(8);
					}
				});

				const Windows.Win32.System.Ole.DROPEFFECT allowedEffects =
					Windows.Win32.System.Ole.DROPEFFECT.DROPEFFECT_COPY |
					Windows.Win32.System.Ole.DROPEFFECT.DROPEFFECT_MOVE |
					Windows.Win32.System.Ole.DROPEFFECT.DROPEFFECT_LINK;
				HRESULT hr;
				Windows.Win32.System.Ole.DROPEFFECT performedEffect;
				try
				{
					hr = PInvoke.SHDoDragDrop(HWND.Null, dataObject, dropSource, allowedEffects, out performedEffect);
				}
				finally
				{
					feederCts.Cancel();
					try { feederTask.Wait(200); } catch { }
				}
				sw.Stop();
				App.Logger.LogDebug(
					"ElevatedDrag: ElapsedMs={Ms}, MIP={Mip}, CapHwnd=0x{Cap:X}, Fed={Moves}/{Ups}, LBtnSync={Sync}, LBtnAsync={Async}, Img={Img}, OleInit=0x{OleHr:X8}, HR=0x{Hr:X8}, Effect={Effect}, QCount={Q}, FirstKey=0x{FK:X}, LastKey=0x{LK:X}, FbCount={Fb}, SeenFx=0x{Fx:X}, Count={Count}",
					sw.ElapsedMilliseconds, mouseInPointer, lastCaptureHwnd, fedMoves, fedUps, lbtnSync, lbtnAsync, imgStatus, (uint)oleHr.Value, (uint)hr.Value, performedEffect,
					dropSource.QueryCount, dropSource.FirstKeyState, dropSource.LastKeyState, dropSource.FeedbackCount, dropSource.SeenEffects, paths.Count);
				return (uint)performedEffect;
			}
			finally
			{
				foreach (ShellItem item in items)
					item.Dispose();
			}
		}

		private static void CancelWindowPointerTree(HWND parent)
		{
			if (parent.IsNull)
				return;

			const uint WM_CANCELMODE = 0x001F;
			PInvoke.SendMessage(parent, WM_CANCELMODE, default, default);
			HWND child = HWND.Null;
			while (true)
			{
				child = PInvoke.FindWindowEx(parent, child, (PCWSTR)null, (PCWSTR)null);
				if (child.IsNull)
					break;
				CancelWindowPointerTree(child);
			}
		}

		private static string AttachDragImage(IDataObject dataObject, IReadOnlyList<string> paths)
		{
			if (paths.Count == 0)
				return "empty";

			try
			{
				var clsidDragDropHelper = new Guid("4657278A-411B-11d2-839A-00C04FD918D0");
				var coHr = PInvoke.CoCreateInstance(clsidDragDropHelper, null, CLSCTX.CLSCTX_INPROC_SERVER, out IDragSourceHelper2? helper);
				if (coHr.Failed || helper is null)
					return $"coHr=0x{(uint)coHr.Value:X8}";

				helper.SetFlags(1 /* DSH_ALLOWDROPDESCRIPTIONTEXT */);

				var shfi = new SHFILEINFOW();
				nuint infoRes;
				fixed (char* pPath = paths[0])
				{
					infoRes = PInvoke.SHGetFileInfo(
						pPath,
						default,
						&shfi,
						(uint)sizeof(SHFILEINFOW),
						SHGFI_FLAGS.SHGFI_ICON | SHGFI_FLAGS.SHGFI_LARGEICON);
				}

				if (infoRes == 0 || shfi.hIcon.IsNull)
					return "noIcon";

				try
				{
					using var bmp = new System.Drawing.Bitmap(64, 64, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
					using (var g = System.Drawing.Graphics.FromImage(bmp))
					{
						g.Clear(System.Drawing.Color.Magenta);
						using var icon = System.Drawing.Icon.FromHandle(shfi.hIcon);
						g.DrawIcon(icon, new System.Drawing.Rectangle(8, 8, 48, 48));

						if (paths.Count > 1)
						{
							var badgeText = paths.Count.ToString();
							using var font = new System.Drawing.Font("Segoe UI", 9f, System.Drawing.FontStyle.Bold);
							using var bgBrush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(0, 120, 212));
							using var fgBrush = new System.Drawing.SolidBrush(System.Drawing.Color.White);
							var textSize = g.MeasureString(badgeText, font);
							var badgeW = Math.Max(18f, textSize.Width + 6f);
							var badgeH = 18f;
							var badgeRect = new System.Drawing.RectangleF(64f - badgeW - 2f, 64f - badgeH - 2f, badgeW, badgeH);
							g.FillRectangle(bgBrush, badgeRect);
							g.DrawString(badgeText, font, fgBrush, badgeRect.X + (badgeW - textSize.Width) / 2f, badgeRect.Y + (badgeH - textSize.Height) / 2f);
						}
					}

					var hBitmap = new Windows.Win32.Graphics.Gdi.HBITMAP(bmp.GetHbitmap());
					var sdi = new SHDRAGIMAGE
					{
						sizeDragImage = new System.Drawing.Size(64, 64),
						ptOffset = new System.Drawing.Point(32, 32),
						hbmpDragImage = hBitmap,
						crColorKey = new COLORREF(0x00FF00FF),
					};

					var initHr = helper.InitializeFromBitmap(sdi, dataObject);
					if (initHr.Failed)
					{
						PInvoke.DeleteObject(new Windows.Win32.Graphics.Gdi.HGDIOBJ(hBitmap.Value));
						return $"initHr=0x{(uint)initHr.Value:X8}";
					}
					return "ok";
				}
				finally
				{
					PInvoke.DestroyIcon(shfi.hIcon);
				}
			}
			catch (Exception ex)
			{
				App.Logger.LogWarning(ex, "AttachDragImage failed.");
				return $"ex:{ex.GetType().Name}";
			}
		}

		private static ShellItem? GetCommonParent(IReadOnlyList<ShellItem> items)
		{
			ShellItem? commonParent = items[0].Parent;
			if (commonParent is null)
				return null;

			try
			{
				ShellPidl commonParentPidl = commonParent.PIDL;
				for (int index = 1; index < items.Count; index++)
				{
					using ShellItem? parent = items[index].Parent;
					if (parent is null || !parent.PIDL.Equals(commonParentPidl))
					{
						commonParent.Dispose();
						return null;
					}
				}

				return commonParent;
			}
			catch
			{
				commonParent.Dispose();
				throw;
			}
		}

		/// <summary>Reads the Shell IDList Array clipboard payload from a data object.</summary>
		public static byte[]? GetShellIdListArray(IDataObject dataObject)
		{
			if (!TryGetData(dataObject, ShellIdListArrayFormat, -1, TYMED.TYMED_HGLOBAL, out STGMEDIUM medium))
				return null;

			void* data = null;
			try
			{
				data = PInvoke.GlobalLock(medium.u.hGlobal);
				nuint size = PInvoke.GlobalSize(medium.u.hGlobal);
				if (data is null || size is 0 || size > int.MaxValue)
					return null;

				byte[] result = new byte[(int)size];
				Marshal.Copy((nint)data, result, 0, result.Length);
				return result;
			}
			finally
			{
				if (data is not null)
					PInvoke.GlobalUnlock(medium.u.hGlobal);
				PInvoke.ReleaseStgMedium(ref medium);
			}
		}

		/// <summary>Gets the current OLE clipboard data object.</summary>
		public static IDataObject? GetClipboard()
			=> PInvoke.OleGetClipboard(out IDataObject dataObject).Succeeded ? dataObject : null;

		/// <summary>Reads virtual-file descriptors from a clipboard data object.</summary>
		public static IReadOnlyList<FileDescriptor>? GetFileDescriptors(IDataObject dataObject)
		{
			if (!TryGetData(dataObject, FileGroupDescriptorFormat, -1, TYMED.TYMED_HGLOBAL, out STGMEDIUM medium))
				return null;

			void* data = null;
			try
			{
				data = PInvoke.GlobalLock(medium.u.hGlobal);
				if (data is null)
					return null;

				FILEGROUPDESCRIPTORW* group = (FILEGROUPDESCRIPTORW*)data;
				nuint dataSize = PInvoke.GlobalSize(medium.u.hGlobal);
				if (group->cItems > int.MaxValue || (nuint)FILEGROUPDESCRIPTORW.SizeOf((int)group->cItems) > dataSize)
					return null;

				var descriptors = new List<FileDescriptor>((int)group->cItems);
				for (int index = 0; index < group->cItems; index++)
				{
					ref FILEDESCRIPTORW descriptor = ref group->fgd[index];
					descriptors.Add(new(descriptor.cFileName.ToString(), (FILE_FLAGS_AND_ATTRIBUTES)descriptor.dwFileAttributes));
				}
				return descriptors;
			}
			finally
			{
				if (data is not null)
					PInvoke.GlobalUnlock(medium.u.hGlobal);
				PInvoke.ReleaseStgMedium(ref medium);
			}
		}

		/// <summary>Gets a virtual file-content stream and transfers ownership of its storage medium to the caller.</summary>
		public static bool TryGetFileContents(IDataObject dataObject, int index, out IStream? stream, out STGMEDIUM medium)
		{
			stream = null;
			if (!TryGetData(dataObject, FileContentsFormat, index, TYMED.TYMED_ISTREAM, out medium) || medium.u.pstm is null)
				return false;

			try
			{
				stream = UniqueComInterfaceMarshaller<IStream>.ConvertToManaged(medium.u.pstm);
			}
			catch
			{
				PInvoke.ReleaseStgMedium(ref medium);
				medium = default;
				throw;
			}
			if (stream is not null)
				return true;

			PInvoke.ReleaseStgMedium(ref medium);
			medium = default;
			return false;
		}

		private static bool TryGetData(IDataObject dataObject, string formatName, int index, TYMED mediumType, out STGMEDIUM medium)
		{
			uint format = PInvoke.RegisterClipboardFormat(formatName);
			FORMATETC formatEtc = new()
			{
				cfFormat = checked((ushort)format),
				dwAspect = (uint)DVASPECT.DVASPECT_CONTENT,
				lindex = index,
				tymed = (uint)mediumType,
			};
			if (dataObject.GetData(formatEtc, out medium).Failed)
				return false;

			if (medium.tymed == mediumType)
				return true;

			PInvoke.ReleaseStgMedium(ref medium);
			medium = default;
			return false;
		}

		private static void SetData(IDataObject dataObject, string formatName, uint value)
		{
			HGLOBAL data = PInvoke.GlobalAlloc(GLOBAL_ALLOC_FLAGS.GMEM_MOVEABLE, sizeof(uint));
			if (data.IsNull)
				throw new OutOfMemoryException();

			bool transferred = false;
			try
			{
				uint* dataPointer = (uint*)PInvoke.GlobalLock(data);
				if (dataPointer is null)
					throw new OutOfMemoryException();
				try
				{
					*dataPointer = value;
				}
				finally
				{
					PInvoke.GlobalUnlock(data);
				}

				SetData(dataObject, checked((ushort)PInvoke.RegisterClipboardFormat(formatName)), data);
				transferred = true;
			}
			finally
			{
				if (!transferred)
					PInvoke.GlobalFree(data);
			}
		}

		private static void SetFileDropList(IDataObject dataObject, IReadOnlyList<string> paths)
		{
			int characterCount = 1;
			foreach (string path in paths)
				characterCount = checked(characterCount + path.Length + 1);

			nuint dataSize = checked((nuint)sizeof(DROPFILES) + (nuint)characterCount * sizeof(char));
			HGLOBAL data = PInvoke.GlobalAlloc(GLOBAL_ALLOC_FLAGS.GMEM_MOVEABLE, dataSize);
			if (data.IsNull)
				throw new OutOfMemoryException();

			bool transferred = false;
			try
			{
				DROPFILES* dropFiles = (DROPFILES*)PInvoke.GlobalLock(data);
				if (dropFiles is null)
					throw new OutOfMemoryException();
				try
				{
					*dropFiles = new()
					{
						pFiles = (uint)sizeof(DROPFILES),
						fWide = true,
					};
					char* destination = (char*)((byte*)dropFiles + dropFiles->pFiles);
					foreach (string path in paths)
					{
						path.AsSpan().CopyTo(new Span<char>(destination, path.Length));
						destination += path.Length;
						*destination++ = '\0';
					}
					*destination = '\0';
				}
				finally
				{
					PInvoke.GlobalUnlock(data);
				}

				SetData(dataObject, CfHDrop, data);
				transferred = true;
			}
			finally
			{
				if (!transferred)
					PInvoke.GlobalFree(data);
			}
		}

		private static void SetData(IDataObject dataObject, ushort formatId, HGLOBAL data)
		{
			FORMATETC format = new()
			{
				cfFormat = formatId,
				dwAspect = (uint)DVASPECT.DVASPECT_CONTENT,
				lindex = -1,
				tymed = (uint)TYMED.TYMED_HGLOBAL,
			};
			STGMEDIUM medium = new()
			{
				tymed = TYMED.TYMED_HGLOBAL,
				u = new() { hGlobal = data },
			};
			dataObject.SetData(format, medium, true).ThrowOnFailure();
		}

		private static void SetClipboard(IDataObject dataObject)
		{
			HRESULT result = default;
			for (int attempt = 0; attempt < ClipboardRetryCount; attempt++)
			{
				result = PInvoke.OleSetClipboard(dataObject);
				if (result.Succeeded)
				{
					result = PInvoke.OleFlushClipboard();
					if (result.Succeeded)
						return;
				}

				if (attempt + 1 < ClipboardRetryCount)
					Thread.Sleep(ClipboardRetryDelay);
			}

			result.ThrowOnFailure();
		}
	}

	[GeneratedComClass]
	internal sealed partial class ElevatedDropSource : Windows.Win32.System.Ole.IDropSource
	{
		public int QueryCount;
		public int FeedbackCount;
		public uint FirstKeyState;
		public uint LastKeyState;
		public uint SeenEffects;

		[return: MarshalAs(UnmanagedType.Error)]
		public HRESULT QueryContinueDrag(BOOL fEscapePressed, Windows.Win32.System.SystemServices.MODIFIERKEYS_FLAGS grfKeyState)
		{
			if (QueryCount == 0)
				FirstKeyState = (uint)grfKeyState;
			LastKeyState = (uint)grfKeyState;
			QueryCount++;

			if (fEscapePressed)
				return new HRESULT(0x00040101); // DRAGDROP_S_CANCEL

			bool lbuttonDown = grfKeyState.HasFlag(Windows.Win32.System.SystemServices.MODIFIERKEYS_FLAGS.MK_LBUTTON)
				|| (PInvoke.GetAsyncKeyState(0x01 /* VK_LBUTTON */) & 0x8000) != 0;
			if (!lbuttonDown)
				return new HRESULT(0x00040100); // DRAGDROP_S_DROP

			return HRESULT.S_OK;
		}

		[return: MarshalAs(UnmanagedType.Error)]
		public HRESULT GiveFeedback(Windows.Win32.System.Ole.DROPEFFECT dwEffect)
		{
			FeedbackCount++;
			SeenEffects |= (uint)dwEffect;
			return new HRESULT(0x00040102); // DRAGDROP_S_USEDEFAULTCURSORS
		}
	}
}
