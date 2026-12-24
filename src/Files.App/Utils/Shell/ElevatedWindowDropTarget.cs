// Copyright (c) Files Community
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Com;
using Windows.Win32.System.Ole;
using Windows.Win32.System.SystemServices;
using Windows.Win32.UI.Shell;

namespace Files.App.Utils.Shell
{
	/// <summary>
	/// Native Win32 OLE <see cref="IDropTarget"/> with <see cref="IDropTargetHelper"/> for elevated/Administrator mode
	/// where WinUI 3's WinRT <c>CoreDragDropManager</c> cannot handle external or cross-pane drag-and-drop.
	/// </summary>
	[GeneratedComClass]
	internal sealed partial class ElevatedWindowDropTarget : IDropTarget
	{
		private const ushort CfHDrop = 15;
		private static readonly Guid ClsidDragDropHelper = new("4657278A-411B-11d2-839A-00C04FD918D0");

		private readonly HWND _hwnd;
		private readonly MainWindow _window;
		private readonly IDropTargetHelper? _dropTargetHelper;
		private IReadOnlyList<string> _currentPaths = [];

		public ElevatedWindowDropTarget(MainWindow window)
		{
			_window = window;
			_hwnd = new HWND(window.WindowHandle);
			if (PInvoke.CoCreateInstance(ClsidDragDropHelper, null, CLSCTX.CLSCTX_INPROC_SERVER, out IDropTargetHelper? helper).Succeeded)
				_dropTargetHelper = helper;
		}

		[return: MarshalAs(UnmanagedType.Error)]
		public unsafe HRESULT DragEnter(IDataObject pDataObj, MODIFIERKEYS_FLAGS grfKeyState, POINTL pt, DROPEFFECT* pdwEffect)
		{
			try
			{
				_currentPaths = ExtractFileDropPaths(pDataObj);
				var effect = EvaluateEffect(_currentPaths, grfKeyState, pt, *pdwEffect);
				*pdwEffect = effect;

				var ptDraw = new System.Drawing.Point(pt.x, pt.y);
				var helperHr = _dropTargetHelper?.DragEnter(_hwnd, pDataObj, &ptDraw, effect) ?? HRESULT.S_FALSE;
				App.Logger.LogDebug("ElevatedDropTarget.DragEnter: paths={Count}, pt=({X},{Y}), effect={Effect}, helperHr=0x{Hr:X8}", _currentPaths.Count, pt.x, pt.y, effect, (uint)helperHr.Value);
			}
			catch (Exception ex)
			{
				App.Logger.LogWarning(ex, "ElevatedWindowDropTarget.DragEnter failed.");
				*pdwEffect = DROPEFFECT.DROPEFFECT_NONE;
			}
			return HRESULT.S_OK;
		}

		[return: MarshalAs(UnmanagedType.Error)]
		public unsafe HRESULT DragOver(MODIFIERKEYS_FLAGS grfKeyState, POINTL pt, DROPEFFECT* pdwEffect)
		{
			try
			{
				var effect = EvaluateEffect(_currentPaths, grfKeyState, pt, *pdwEffect);
				*pdwEffect = effect;

				var ptDraw = new System.Drawing.Point(pt.x, pt.y);
				_dropTargetHelper?.DragOver(&ptDraw, effect);
			}
			catch (Exception ex)
			{
				App.Logger.LogWarning(ex, "ElevatedWindowDropTarget.DragOver failed.");
				*pdwEffect = DROPEFFECT.DROPEFFECT_NONE;
			}
			return HRESULT.S_OK;
		}

		[return: MarshalAs(UnmanagedType.Error)]
		public HRESULT DragLeave()
		{
			_currentPaths = [];
			try
			{
				_dropTargetHelper?.DragLeave();
			}
			catch
			{
			}
			return HRESULT.S_OK;
		}

		[return: MarshalAs(UnmanagedType.Error)]
		public unsafe HRESULT Drop(IDataObject pDataObj, MODIFIERKEYS_FLAGS grfKeyState, POINTL pt, DROPEFFECT* pdwEffect)
		{
			try
			{
				var paths = _currentPaths.Count > 0 ? _currentPaths : ExtractFileDropPaths(pDataObj);
				var effect = EvaluateEffect(paths, grfKeyState, pt, *pdwEffect);
				*pdwEffect = effect;

				var ptDraw = new System.Drawing.Point(pt.x, pt.y);
				_dropTargetHelper?.Drop(pDataObj, &ptDraw, effect);
				App.Logger.LogDebug("ElevatedDropTarget.Drop: paths={Count}, pt=({X},{Y}), effect={Effect}", paths.Count, pt.x, pt.y, effect);

				if (effect != DROPEFFECT.DROPEFFECT_NONE && paths.Count > 0)
				{
					var dropPointDips = ScreenToClientDips(pt);
					var forceCopy = effect == DROPEFFECT.DROPEFFECT_COPY;
					var forceMove = effect == DROPEFFECT.DROPEFFECT_MOVE;
					EnqueueDrop(paths.ToArray(), dropPointDips, forceCopy, forceMove);
				}
			}
			catch (Exception ex)
			{
				App.Logger.LogWarning(ex, "ElevatedWindowDropTarget.Drop failed.");
				*pdwEffect = DROPEFFECT.DROPEFFECT_NONE;
			}
			finally
			{
				_currentPaths = [];
			}
			return HRESULT.S_OK;
		}

		private void EnqueueDrop(string[] pathsCopy, Windows.Foundation.Point dropPointDips, bool forceCopy, bool forceMove)
		{
			_window.DispatcherQueue.TryEnqueue(async () =>
			{
				try
				{
					var paneHolder = GetPaneHolder();
					if (paneHolder is not null)
						await paneHolder.HandleExternalFileDropAsync(pathsCopy, dropPointDips, forceCopy, forceMove);
				}
				catch (Exception ex)
				{
					App.Logger.LogWarning(ex, "ElevatedWindowDropTarget.Drop execution failed.");
				}
			});
		}

		private DROPEFFECT EvaluateEffect(IReadOnlyList<string> paths, MODIFIERKEYS_FLAGS grfKeyState, POINTL screenPt, DROPEFFECT allowed)
		{
			if (paths.Count == 0)
				return DROPEFFECT.DROPEFFECT_NONE;

			var paneHolder = GetPaneHolder();
			if (paneHolder is null)
				return DROPEFFECT.DROPEFFECT_NONE;

			var clientDips = ScreenToClientDips(screenPt);
			var forceCopy = grfKeyState.HasFlag(MODIFIERKEYS_FLAGS.MK_CONTROL);
			var forceMove = grfKeyState.HasFlag(MODIFIERKEYS_FLAGS.MK_SHIFT);

			var desired = paneHolder.EvaluateExternalFileDrop(paths, clientDips, forceCopy, forceMove);
			return desired switch
			{
				Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move when allowed.HasFlag(DROPEFFECT.DROPEFFECT_MOVE) => DROPEFFECT.DROPEFFECT_MOVE,
				Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy when allowed.HasFlag(DROPEFFECT.DROPEFFECT_COPY) => DROPEFFECT.DROPEFFECT_COPY,
				Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move when allowed.HasFlag(DROPEFFECT.DROPEFFECT_COPY) => DROPEFFECT.DROPEFFECT_COPY,
				_ => DROPEFFECT.DROPEFFECT_NONE,
			};
		}

		private Windows.Foundation.Point ScreenToClientDips(POINTL screenPt)
		{
			var clientPt = new System.Drawing.Point(screenPt.x, screenPt.y);
			PInvoke.ScreenToClient(_hwnd, ref clientPt);
			var scale = (_window.Content as FrameworkElement)?.XamlRoot?.RasterizationScale ?? 1.0;
			return new Windows.Foundation.Point(clientPt.X / scale, clientPt.Y / scale);
		}

		private static IShellPanesPage? GetPaneHolder()
		{
			return Ioc.Default.GetService<IContentPageContext>()?.ShellPage?.PaneHolder
				?? (MainPageViewModel.AppInstances.ElementAtOrDefault(App.AppModel.TabStripSelectedIndex)?.TabItemContent as IShellPanesPage)
				?? (MainPageViewModel.AppInstances.FirstOrDefault()?.TabItemContent as IShellPanesPage);
		}

		private static unsafe IReadOnlyList<string> ExtractFileDropPaths(IDataObject dataObject)
		{
			var format = new FORMATETC
			{
				cfFormat = CfHDrop,
				dwAspect = (uint)DVASPECT.DVASPECT_CONTENT,
				lindex = -1,
				tymed = (uint)TYMED.TYMED_HGLOBAL,
			};

			if (dataObject.GetData(format, out STGMEDIUM medium).Failed)
				return [];

			try
			{
				if (medium.tymed != TYMED.TYMED_HGLOBAL || medium.u.hGlobal.IsNull)
					return [];

				var hDrop = new HDROP(medium.u.hGlobal.Value);
				uint count = PInvoke.DragQueryFile(hDrop, uint.MaxValue, Span<char>.Empty);
				if (count == 0)
					return [];

				var result = new List<string>((int)Math.Min(count, 4096));
				for (uint i = 0; i < count; i++)
				{
					uint needed = PInvoke.DragQueryFile(hDrop, i, Span<char>.Empty);
					if (needed == 0)
						continue;

					char[] buffer = new char[needed + 1];
					uint copied = PInvoke.DragQueryFile(hDrop, i, buffer);
					if (copied > 0)
					{
						var path = new string(buffer, 0, (int)copied);
						if (!string.IsNullOrWhiteSpace(path))
							result.Add(Path.GetFullPath(path));
					}
				}
				return result;
			}
			finally
			{
				PInvoke.ReleaseStgMedium(ref medium);
			}
		}
	}
}
