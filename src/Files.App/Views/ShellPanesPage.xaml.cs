// Copyright (c) Files Community
// Licensed under the MIT License.

using CommunityToolkit.WinUI;
using Files.App.Controls;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using System.Numerics;
using System.Runtime.CompilerServices;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.UI.ViewManagement;
using WinRT;
using GridSplitter = Files.App.Controls.GridSplitter;

namespace Files.App.Views
{
	/// <summary>
	/// Represents <see cref="Page"/> that holds 1 to 4 independent tabbed panes.
	/// </summary>
	public sealed partial class ShellPanesPage : Page, IShellPanesPage, ITabBarItemContent, INotifyPropertyChanged
	{
		// Dependency injections

		private IGeneralSettingsService GeneralSettingsService { get; } = Ioc.Default.GetRequiredService<IGeneralSettingsService>();
		private IContentPageContext ContentPageContext { get; } = Ioc.Default.GetRequiredService<IContentPageContext>();
		private AppModel AppModel { get; } = Ioc.Default.GetRequiredService<AppModel>();

		// Constants

		private const string ShellBorderFocusOnState = "ShellBorderFocusOnState";
		private const string ShellBorderFocusOffState = "ShellBorderFocusOffState";
		private const string ShellBorderDualPaneOffState = "ShellBorderDualPaneOffState";
		private const int MaxPanes = 4;

		// Fields

		private readonly List<PaneTabHost> _paneHosts = [];
		private readonly List<GridSplitter> _splitters = [];
		private readonly PointerEventHandler _panePointerPressedHandler;
		private bool _isRestoringSession;

		// Properties

		public int PaneCount => _paneHosts.Count;
		public int MaxPaneCount => MaxPanes;

		public bool IsLeftPaneActive
			=> _paneHosts.Count > 0 && _paneHosts[0].ContainsShellPage(ActivePane);

		public bool IsRightPaneActive
			=> _paneHosts.Count > 1 && _paneHosts[1].ContainsShellPage(ActivePane);

		public IFilesystemHelpers FilesystemHelpers
			=> ActivePane?.FilesystemHelpers!;

		public bool IsMultiPaneActive
			=> _paneHosts.Count > 1;

		public bool IsMultiPaneAvailable
		{
			get
			{
				try
				{
					return !AppModel.IsMainWindowClosed && MainWindow.Instance.Bounds.Width > Constants.UI.MultiplePaneWidthThreshold;
				}
				catch
				{
					return false;
				}
			}
		}

		public IShellPage? ActivePaneOrColumn
		{
			get
			{
				if (ActivePane is not null && ActivePane.IsColumnView && ActivePane.SlimContentPage is ColumnsLayoutPage columnLayoutPage)
					return columnLayoutPage.ActiveColumnShellPage;

				return ActivePane ?? GetPane(0);
			}
		}

		private ShellPaneArrangement _ShellPaneArrangement;
		public ShellPaneArrangement ShellPaneArrangement
		{
			get => _ShellPaneArrangement;
			set
			{
				if (_ShellPaneArrangement != value)
				{
					_ShellPaneArrangement = value;
					ArrangePanes();
					NotifyPropertyChanged(nameof(ShellPaneArrangement));
					Pane_ContentChanged(null, null!);
				}
			}
		}

		private bool _WindowIsCompact;
		public bool WindowIsCompact
		{
			get => _WindowIsCompact;
			set
			{
				if (value != _WindowIsCompact)
				{
					_WindowIsCompact = value;
					NotifyPropertyChanged(nameof(IsMultiPaneAvailable));
				}
			}
		}

		private TabBarItemParameter? _TabBarItemParameter;
		public TabBarItemParameter? TabBarItemParameter
		{
			get => _TabBarItemParameter;
			set
			{
				if (_TabBarItemParameter != value)
				{
					_TabBarItemParameter = value;
					ContentChanged?.Invoke(this, value!);
				}
			}
		}

		private NavigationParams? _NavParamsLeft;
		public NavigationParams? NavParamsLeft
		{
			get => _NavParamsLeft;
			set
			{
				if (_NavParamsLeft != value)
				{
					_NavParamsLeft = value;
					NotifyPropertyChanged(nameof(NavParamsLeft));

					if (_paneHosts.Count > 0 && value is not null)
						_paneHosts[0].NavigateActiveTab(value);
				}
			}
		}

		private NavigationParams? _NavParamsRight;
		public NavigationParams? NavParamsRight
		{
			get => _NavParamsRight;
			set
			{
				if (_NavParamsRight != value)
				{
					_NavParamsRight = value;
					NotifyPropertyChanged(nameof(NavParamsRight));

					if (_paneHosts.Count > 1 && value is not null)
						_paneHosts[1].NavigateActiveTab(value);
				}
			}
		}

		private IShellPage? _ActivePane;
		public IShellPage? ActivePane
		{
			get => _ActivePane;
			set
			{
				if (_ActivePane != value)
				{
					_ActivePane = value;

					foreach (var host in _paneHosts)
					{
						foreach (var shellPage in host.GetAllShellPages())
							shellPage.IsCurrentInstance = false;
					}

					if (ActivePane is not null)
						ActivePane.IsCurrentInstance = IsCurrentInstance;

					NotifyPropertyChanged(nameof(ActivePane));
					NotifyPropertyChanged(nameof(IsLeftPaneActive));
					NotifyPropertyChanged(nameof(IsRightPaneActive));
					NotifyPropertyChanged(nameof(ActivePaneOrColumn));
					NotifyPropertyChanged(nameof(FilesystemHelpers));

					SetShadow();
					Pane_ContentChanged(ActivePane, ActivePane?.TabBarItemParameter!);
				}
			}
		}

		private bool _IsCurrentInstance;
		public bool IsCurrentInstance
		{
			get => _IsCurrentInstance;
			set
			{
				if (_IsCurrentInstance == value)
					return;

				_IsCurrentInstance = value;

				foreach (var host in _paneHosts)
				{
					foreach (var shellPage in host.GetAllShellPages())
						shellPage.IsCurrentInstance = false;
				}

				if (ActivePane is not null)
				{
					ActivePane.IsCurrentInstance = value;

					if (value && ActivePane is BaseShellPage baseShellPage)
						baseShellPage.ContentPage?.ItemManipulationModel.FocusFileList();
				}

				CurrentInstanceChanged?.Invoke(null, this);
			}
		}

		// Events

		public static event EventHandler<ShellPanesPage>? CurrentInstanceChanged;
		public event EventHandler<TabBarItemParameter>? ContentChanged;
		public event PropertyChangedEventHandler? PropertyChanged;

		// Constructor

		public ShellPanesPage()
		{
			_panePointerPressedHandler = Pane_PointerPressed;
			InitializeComponent();

			_ShellPaneArrangement = GeneralSettingsService.ShellPaneArrangementOption;
			if (_ShellPaneArrangement is ShellPaneArrangement.None)
				_ShellPaneArrangement = ShellPaneArrangement.Vertical;

			// Initialize the default pane
			AddPane();
			ActivePane = GetPane(0);

			try
			{
				_WindowIsCompact = MainWindow.Instance.Bounds.Width <= Constants.UI.MultiplePaneWidthThreshold;
				MainWindow.Instance.SizeChanged += MainWindow_SizeChanged;
			}
			catch (Exception)
			{
				_WindowIsCompact = false;
			}

			if (IsMultiPaneAvailable && GeneralSettingsService.AlwaysOpenDualPaneInNewTab)
				AddPane();

			TabBar.TabDragStarted += TabBar_TabDragStarted;
			TabBar.TabDragCompleted += TabBar_TabDragCompleted;
		}

		// Public methods

		/// <inheritdoc/>
		public void OpenSecondaryPane(string path = "", ShellPaneArrangement arrangement = ShellPaneArrangement.None)
		{
			AddNewPane(path, arrangement);
		}

		/// <inheritdoc/>
		public void AddNewPane(string path = "", ShellPaneArrangement arrangement = ShellPaneArrangement.None)
		{
			if (_paneHosts.Count >= MaxPanes)
				return;

			var targetArrangement = arrangement;
			if (targetArrangement is ShellPaneArrangement.None)
			{
				targetArrangement = _paneHosts.Count >= 2
					? ShellPaneArrangement.Grid
					: GeneralSettingsService.ShellPaneArrangementOption is ShellPaneArrangement.None
						? ShellPaneArrangement.Vertical
						: GeneralSettingsService.ShellPaneArrangementOption;
			}

			var targetPath = string.IsNullOrEmpty(path) ? "Home" : path;
			var host = AddPane(targetArrangement, targetPath);
			if (host.ActiveShellPage is not null)
				ActivePane = host.ActiveShellPage;
		}

		/// <inheritdoc/>
		public void SetPaneCount(int count, ShellPaneArrangement arrangement = ShellPaneArrangement.None)
		{
			count = Math.Clamp(count, 1, MaxPanes);

			if (arrangement is not ShellPaneArrangement.None)
				_ShellPaneArrangement = arrangement;
			else if (count >= 3)
				_ShellPaneArrangement = ShellPaneArrangement.Grid;
			else if (_ShellPaneArrangement is ShellPaneArrangement.None or ShellPaneArrangement.Grid)
				_ShellPaneArrangement = ShellPaneArrangement.Vertical;

			var defaultPath = ActivePane?.ShellViewModel?.WorkingDirectory
				?? ActivePane?.TabBarItemParameter?.NavigationParameter as string
				?? "Home";

			while (_paneHosts.Count < count)
				CreatePaneHost(defaultPath);

			while (_paneHosts.Count > count)
				DisposeAndRemovePaneHost(_paneHosts.Count - 1);

			ArrangePanes();

			if (ActivePane is null || FindHostForShellPage(ActivePane) is null)
				ActivePane = GetPane(0);

			SetShadow();
			NotifyPaneCountChanged();
			NotifyPropertyChanged(nameof(ShellPaneArrangement));
			Pane_ContentChanged(ActivePane, ActivePane?.TabBarItemParameter!);
		}

		/// <inheritdoc/>
		public void OpenNewTabInActivePane(string? path = null, string? selectItem = null)
		{
			var host = GetActiveHost() ?? _paneHosts.FirstOrDefault();
			if (host is null)
				return;

			var targetPath = !string.IsNullOrEmpty(path)
				? path
				: host.ActiveShellPage?.ShellViewModel?.WorkingDirectory
					?? host.ActiveShellPage?.TabBarItemParameter?.NavigationParameter as string
					?? "Home";

			var page = host.AddTab(targetPath, selectItem: selectItem, activate: true);
			ActivePane = page;
			FocusActivePane();
		}

		/// <inheritdoc/>
		public bool CloseActiveTabInActivePane()
		{
			var host = GetActiveHost();
			if (host is null)
				return false;

			return host.CloseActiveTab();
		}

		/// <inheritdoc/>
		public void SelectNextTabInActivePane()
		{
			GetActiveHost()?.SelectNextTab();
		}

		/// <inheritdoc/>
		public void SelectPreviousTabInActivePane()
		{
			GetActiveHost()?.SelectPreviousTab();
		}

		/// <inheritdoc/>
		public bool SelectTabByIndexInActivePane(int index)
		{
			return GetActiveHost()?.SelectTabByIndex(index) ?? false;
		}

		/// <inheritdoc/>
		public DataPackageOperation EvaluateExternalFileDrop(IReadOnlyList<string> paths, Windows.Foundation.Point clientPointDips, bool forceCopy, bool forceMove)
		{
			if (paths.Count == 0)
				return DataPackageOperation.None;

			var targetPane = HitTestPaneAtPoint(clientPointDips);
			if (targetPane is null || targetPane.InstanceViewModel.IsPageTypeSearchResults || targetPane.ShellViewModel is null)
				return DataPackageOperation.None;

			var workingDirectoryPath = targetPane.ShellViewModel.WorkingDirectory;
			if (string.IsNullOrWhiteSpace(workingDirectoryPath) ||
				string.Equals(workingDirectoryPath, "Home", StringComparison.OrdinalIgnoreCase))
			{
				return DataPackageOperation.None;
			}

			var workingDirectory = workingDirectoryPath.TrimPath()!;
			var normalizedDest = workingDirectory.TrimEnd('\\', '/');
			var sameDrive = true;
			var destRoot = System.IO.Path.GetPathRoot(normalizedDest);

			foreach (var rawPath in paths)
			{
				if (string.IsNullOrWhiteSpace(rawPath))
					continue;
				var normalizedSrc = rawPath.TrimEnd('\\', '/');
				var srcParent = System.IO.Path.GetDirectoryName(normalizedSrc)?.TrimEnd('\\', '/');
				if (string.Equals(srcParent, normalizedDest, StringComparison.OrdinalIgnoreCase) ||
					string.Equals(normalizedSrc, normalizedDest, StringComparison.OrdinalIgnoreCase) ||
					normalizedDest.StartsWith(normalizedSrc + "\\", StringComparison.OrdinalIgnoreCase))
				{
					return DataPackageOperation.None;
				}
				if (!string.Equals(System.IO.Path.GetPathRoot(normalizedSrc), destRoot, StringComparison.OrdinalIgnoreCase))
					sameDrive = false;
			}

			var isRecycleBin = workingDirectory.StartsWith(Constants.UserEnvironmentPaths.RecycleBinPath, StringComparison.Ordinal);
			if (forceCopy)
				return DataPackageOperation.Copy;
			if (forceMove || isRecycleBin || sameDrive)
				return DataPackageOperation.Move;
			return DataPackageOperation.Copy;
		}

		private IShellPage? HitTestPaneAtPoint(Windows.Foundation.Point clientPointDips)
		{
			foreach (var host in _paneHosts)
			{
				try
				{
					var topLeft = host.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0));
					var rect = new Windows.Foundation.Rect(topLeft.X, topLeft.Y, host.ActualWidth, host.ActualHeight);
					if (rect.Contains(clientPointDips))
						return host.ActiveShellPage;
				}
				catch
				{
				}
			}
			return null;
		}

		/// <inheritdoc/>
		public async Task HandleExternalFileDropAsync(IReadOnlyList<string> paths, Windows.Foundation.Point clientPointDips, bool forceCopy, bool forceMove)
		{
			if (paths.Count == 0)
				return;

			var targetPane = HitTestPaneAtPoint(clientPointDips) ?? ActivePaneOrColumn ?? GetPane(0);
			if (targetPane is null || targetPane.InstanceViewModel.IsPageTypeSearchResults || targetPane.ShellViewModel is null)
				return;

			var workingDirectoryPath = targetPane.ShellViewModel.WorkingDirectory;
			if (string.IsNullOrWhiteSpace(workingDirectoryPath) ||
				string.Equals(workingDirectoryPath, "Home", StringComparison.OrdinalIgnoreCase))
			{
				return;
			}

			var workingDirectory = workingDirectoryPath.TrimPath()!;
			var sourceItems = new List<IStorageItemWithPath>(paths.Count);
			foreach (var rawPath in paths)
			{
				if (string.IsNullOrWhiteSpace(rawPath))
					continue;
				var fullPath = System.IO.Path.GetFullPath(rawPath);
				var isDirectory = Win32Helper.HasFileAttribute(fullPath, System.IO.FileAttributes.Directory);
				sourceItems.Add(StorageHelpers.FromPathAndType(fullPath, isDirectory ? FilesystemItemType.Directory : FilesystemItemType.File));
			}

			if (sourceItems.Count == 0 ||
				sourceItems.AreItemsAlreadyInFolder(workingDirectoryPath) ||
				sourceItems.ContainsDestinationOrAncestor(workingDirectoryPath))
			{
				return;
			}

			ActivePane = targetPane;

			var destinations = sourceItems
				.Select(item => System.IO.Path.Combine(workingDirectory, System.IO.Path.GetFileName(item.Path.TrimEnd('\\', '/'))))
				.ToList();

			var isRecycleBin = workingDirectory.StartsWith(Constants.UserEnvironmentPaths.RecycleBinPath, StringComparison.Ordinal);
			var shouldMove = !forceCopy && (forceMove || isRecycleBin || sourceItems.AreItemsInSameDrive(workingDirectoryPath));

			if (shouldMove)
				await targetPane.FilesystemHelpers.MoveItemsAsync(sourceItems, destinations, true, true);
			else
				await targetPane.FilesystemHelpers.CopyItemsAsync(sourceItems, destinations, true, true);
		}

		/// <inheritdoc/>
		public void OpenInOtherPane(string path)
		{
			if (!IsMultiPaneActive || string.IsNullOrEmpty(path))
				return;

			var activeIndex = GetActiveHostIndex();
			var nextIndex = (activeIndex + 1) % _paneHosts.Count;
			var otherPane = _paneHosts[nextIndex].ActiveShellPage;
			if (otherPane is null)
				return;

			otherPane.NavigateToPath(path);
			ActivePane = otherPane;
			otherPane.Focus(FocusState.Programmatic);
		}

		/// <inheritdoc/>
		public void ArrangePanes(ShellPaneArrangement arrangement = ShellPaneArrangement.None)
		{
			if (arrangement is not ShellPaneArrangement.None)
				_ShellPaneArrangement = arrangement;

			// Remove only old splitters (keep surviving PaneTabHost instances continuously attached to RootGrid
			// so existing panes never unload/reload their visual tree or break WinUI MenuFlyout / ContextFlyout state).
			ClearSplitters();
			RootGrid.RowDefinitions.Clear();
			RootGrid.ColumnDefinitions.Clear();

			var count = _paneHosts.Count;
			if (count == 0)
				return;

			if (count == 1)
			{
				RootGrid.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
				RootGrid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
				PlaceHost(_paneHosts[0], 0, 0, 1, 1);
				SetShadow();
				return;
			}

			if (_ShellPaneArrangement is ShellPaneArrangement.Grid && count >= 3)
			{
				// 2x2 Grid with horizontal + vertical splitters
				RootGrid.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star), MinHeight = 100d });
				RootGrid.RowDefinitions.Add(new() { Height = new(6) });
				RootGrid.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star), MinHeight = 100d });

				RootGrid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star), MinWidth = 100d });
				RootGrid.ColumnDefinitions.Add(new() { Width = new(6) });
				RootGrid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star), MinWidth = 100d });

				PlaceHost(_paneHosts[0], 0, 0, 1, 1);
				PlaceHost(_paneHosts[1], 0, 2, 1, 1);

				if (count == 3)
				{
					PlaceHost(_paneHosts[2], 2, 0, 1, 3);
					AddSplitter(GridResizeDirection.Columns, row: 0, col: 1, rowSpan: 1, colSpan: 1);
					AddSplitter(GridResizeDirection.Rows, row: 1, col: 0, rowSpan: 1, colSpan: 3);
				}
				else
				{
					PlaceHost(_paneHosts[2], 2, 0, 1, 1);
					PlaceHost(_paneHosts[3], 2, 2, 1, 1);
					AddSplitter(GridResizeDirection.Columns, row: 0, col: 1, rowSpan: 3, colSpan: 1);
					AddSplitter(GridResizeDirection.Rows, row: 1, col: 0, rowSpan: 1, colSpan: 3);
				}
			}
			else if (_ShellPaneArrangement is ShellPaneArrangement.Horizontal)
			{
				RootGrid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
				for (int i = 0; i < count; i++)
				{
					if (i > 0)
					{
						RootGrid.RowDefinitions.Add(new() { Height = new(6) });
						AddSplitter(GridResizeDirection.Rows, row: RootGrid.RowDefinitions.Count - 1, col: 0, rowSpan: 1, colSpan: 1);
					}

					RootGrid.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star), MinHeight = 100d });
					PlaceHost(_paneHosts[i], RootGrid.RowDefinitions.Count - 1, 0, 1, 1);
				}
			}
			else
			{
				RootGrid.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star) });
				for (int i = 0; i < count; i++)
				{
					if (i > 0)
					{
						RootGrid.ColumnDefinitions.Add(new() { Width = new(6) });
						AddSplitter(GridResizeDirection.Columns, row: 0, col: RootGrid.ColumnDefinitions.Count - 1, rowSpan: 1, colSpan: 1);
					}

					RootGrid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star), MinWidth = 100d });
					PlaceHost(_paneHosts[i], 0, RootGrid.ColumnDefinitions.Count - 1, 1, 1);
				}
			}

			SetShadow();
		}

		/// <inheritdoc/>
		public void CloseOtherPane()
		{
			if (!IsMultiPaneActive)
				return;

			var activeIndex = GetActiveHostIndex();
			if (activeIndex < 0)
				activeIndex = 0;

			for (int i = _paneHosts.Count - 1; i >= 0; i--)
			{
				if (i != activeIndex)
					DisposeAndRemovePaneHost(i);
			}

			ArrangePanes();
			ActivePane = GetPane(0);
			GetPane(0)?.Focus(FocusState.Programmatic);
			NotifyPaneCountChanged();
			Pane_ContentChanged(ActivePane, ActivePane?.TabBarItemParameter!);
		}

		/// <inheritdoc/>
		public void CloseActivePane()
		{
			if (_paneHosts.Count <= 1)
				return;

			var activeIndex = GetActiveHostIndex();
			if (activeIndex < 0)
				activeIndex = _paneHosts.Count - 1;

			RemovePane(activeIndex);
			FocusActivePane();
		}

		/// <inheritdoc/>
		public void FocusOtherPane()
		{
			if (!IsMultiPaneActive)
				return;

			var activeIndex = GetActiveHostIndex();
			var nextIndex = (activeIndex + 1) % _paneHosts.Count;
			ActivePane = _paneHosts[nextIndex].ActiveShellPage;
			FocusActivePane();
		}

		/// <inheritdoc/>
		public void FocusActivePane()
		{
			var activePane = ActivePaneOrColumn as BaseShellPage;

			if (activePane?.ShellViewModel?.FilesAndFolders?.Count == 0 &&
				!UIHelpers.IsTextInputFocused(activePane.XamlRoot))
				return;

			activePane?.Focus(FocusState.Programmatic);
			activePane?.ContentPage?.ItemManipulationModel.FocusFileList();
		}

		/// <inheritdoc/>
		public IEnumerable<ModernShellPage> GetPanes()
		{
			foreach (var host in _paneHosts)
			{
				if (host.ActiveShellPage is not null)
					yield return host.ActiveShellPage;
			}
		}

		// Private methods

		private ModernShellPage? GetPane(int index = -1)
		{
			if (index < 0 || index >= _paneHosts.Count)
				return null;

			return _paneHosts[index].ActiveShellPage;
		}

		private int GetPaneCount() => _paneHosts.Count;

		private PaneTabHost? GetActiveHost()
		{
			return FindHostForShellPage(ActivePane) ?? _paneHosts.FirstOrDefault();
		}

		private int GetActiveHostIndex()
		{
			var host = FindHostForShellPage(ActivePane);
			return host is null ? -1 : _paneHosts.IndexOf(host);
		}

		private PaneTabHost? FindHostForShellPage(IShellPage? shellPage)
		{
			if (shellPage is null)
				return null;

			return _paneHosts.FirstOrDefault(h => h.ContainsShellPage(shellPage));
		}

		private PaneTabHost AddPane(ShellPaneArrangement arrangement = ShellPaneArrangement.None, string? initialPath = null)
		{
			if (arrangement is not ShellPaneArrangement.None)
				_ShellPaneArrangement = arrangement;
			else if (_paneHosts.Count >= 2)
				_ShellPaneArrangement = ShellPaneArrangement.Grid;

			var host = CreatePaneHost(initialPath);
			ArrangePanes();
			ActivePane = host.ActiveShellPage;
			NotifyPaneCountChanged();
			return host;
		}

		private PaneTabHost CreatePaneHost(string? initialPath = null)
		{
			var host = new PaneTabHost(this);
			host.ShellPageCreated += Host_ShellPageCreated;
			host.ShellPageDisposing += Host_ShellPageDisposing;
			host.ActiveShellPageChanged += Host_ActiveShellPageChanged;
			host.PaneActivated += Host_PaneActivated;
			host.ClosePaneRequested += Host_ClosePaneRequested;
			host.TabContentChanged += Host_TabContentChanged;

			_paneHosts.Add(host);
			host.AddTab(initialPath ?? "Home", activate: true);
			return host;
		}

		private void RemovePane(int index)
		{
			if (index < 0 || index >= _paneHosts.Count || _paneHosts.Count <= 1)
				return;

			DisposeAndRemovePaneHost(index);

			if (_paneHosts.Count <= 2 && _ShellPaneArrangement is ShellPaneArrangement.Grid)
				_ShellPaneArrangement = ShellPaneArrangement.Vertical;

			ArrangePanes();

			var nextIndex = Math.Min(index, _paneHosts.Count - 1);
			ActivePane = _paneHosts[nextIndex].ActiveShellPage;
			SetShadow();
			NotifyPaneCountChanged();
			Pane_ContentChanged(ActivePane, ActivePane?.TabBarItemParameter!);
		}

		private void DisposeAndRemovePaneHost(int index)
		{
			var host = _paneHosts[index];
			_paneHosts.RemoveAt(index);
			RootGrid.Children.Remove(host);

			host.ShellPageCreated -= Host_ShellPageCreated;
			host.ShellPageDisposing -= Host_ShellPageDisposing;
			host.ActiveShellPageChanged -= Host_ActiveShellPageChanged;
			host.PaneActivated -= Host_PaneActivated;
			host.ClosePaneRequested -= Host_ClosePaneRequested;
			host.TabContentChanged -= Host_TabContentChanged;
			host.Dispose();
		}

		private void PlaceHost(PaneTabHost host, int row, int col, int rowSpan, int colSpan)
		{
			Grid.SetRow(host, row);
			Grid.SetColumn(host, col);
			Grid.SetRowSpan(host, rowSpan);
			Grid.SetColumnSpan(host, colSpan);
			if (!RootGrid.Children.Contains(host))
				RootGrid.Children.Add(host);
		}

		private void AddSplitter(GridResizeDirection direction, int row, int col, int rowSpan, int colSpan)
		{
			var sizer = new GridSplitter()
			{
				IsTabStop = false,
				ResizeDirection = direction,
				Width = direction == GridResizeDirection.Columns ? 4 : double.NaN,
				Height = direction == GridResizeDirection.Rows ? 4 : double.NaN
			};
			sizer.DoubleTapped += Sizer_OnDoubleTapped;
			sizer.Loaded += Sizer_Loaded;
			sizer.ManipulationCompleted += Sizer_ManipulationCompleted;
			sizer.ManipulationStarted += Sizer_ManipulationStarted;

			Grid.SetRow(sizer, row);
			Grid.SetColumn(sizer, col);
			Grid.SetRowSpan(sizer, rowSpan);
			Grid.SetColumnSpan(sizer, colSpan);

			_splitters.Add(sizer);
			RootGrid.Children.Add(sizer);
		}

		private void ClearSplitters()
		{
			foreach (var sizer in _splitters)
			{
				sizer.DoubleTapped -= Sizer_OnDoubleTapped;
				sizer.Loaded -= Sizer_Loaded;
				sizer.ManipulationCompleted -= Sizer_ManipulationCompleted;
				sizer.ManipulationStarted -= Sizer_ManipulationStarted;
				RootGrid.Children.Remove(sizer);
			}
			_splitters.Clear();
		}

		private void NotifyPaneCountChanged()
		{
			NotifyPropertyChanged(nameof(PaneCount));
			NotifyPropertyChanged(nameof(IsMultiPaneActive));
			NotifyPropertyChanged(nameof(IsLeftPaneActive));
			NotifyPropertyChanged(nameof(IsRightPaneActive));
		}

		private void SetShadow()
		{
			var isMulti = IsMultiPaneActive;
			var activeHost = GetActiveHost();

			foreach (var host in _paneHosts)
			{
				var isActiveHost = ReferenceEquals(host, activeHost);
				host.SetPaneState(isActiveHost, isMulti);

				if (host.ActiveShellPage is ModernShellPage shellPage)
				{
					shellPage.RootGrid.Translation = Vector3.Zero;
					if (isMulti)
						VisualStateManager.GoToState(shellPage, isActiveHost ? ShellBorderFocusOnState : ShellBorderFocusOffState, true);
					else
						VisualStateManager.GoToState(shellPage, ShellBorderDualPaneOffState, true);
				}
			}
		}

		// Override methods

		protected override void OnNavigatedTo(NavigationEventArgs eventArgs)
		{
			base.OnNavigatedTo(eventArgs);

			_isRestoringSession = true;
			try
			{
				if (eventArgs.Parameter is string navPath)
				{
					NavParamsLeft = new() { NavPath = navPath };
					if (_paneHosts.Count > 1)
						NavParamsRight = new() { NavPath = "Home" };
				}
				else if (eventArgs.Parameter is PaneNavigationArguments paneArgs)
				{
					if (paneArgs.Panes is { Count: > 0 } savedPanes)
					{
						var targetCount = Math.Clamp(savedPanes.Count, 1, MaxPanes);
						if (!IsMultiPaneAvailable)
							targetCount = 1;

						while (_paneHosts.Count < targetCount)
							CreatePaneHost("Home");
						while (_paneHosts.Count > targetCount)
							DisposeAndRemovePaneHost(_paneHosts.Count - 1);

						for (int i = 0; i < targetCount; i++)
						{
							var paneState = savedPanes[i];
							if (paneState.TabPaths is { Count: > 0 })
								_paneHosts[i].RestoreTabs(paneState.TabPaths, paneState.SelectedTabIndex);
						}

						if (paneArgs.ShellPaneArrangement is not ShellPaneArrangement.None)
							_ShellPaneArrangement = paneArgs.ShellPaneArrangement;
						else if (targetCount >= 3)
							_ShellPaneArrangement = ShellPaneArrangement.Grid;

						ArrangePanes();

						var activeIdx = Math.Clamp(paneArgs.ActivePaneIndex, 0, _paneHosts.Count - 1);
						ActivePane = _paneHosts[activeIdx].ActiveShellPage;
						NotifyPaneCountChanged();
						NotifyPropertyChanged(nameof(ShellPaneArrangement));
					}
					else
					{
						NavParamsLeft = new()
						{
							NavPath = paneArgs.LeftPaneNavPathParam,
							SelectItem = paneArgs.LeftPaneSelectItemParam
						};

						if (_paneHosts.Count == 1 &&
							IsMultiPaneAvailable &&
							paneArgs.RightPaneNavPathParam is not null)
							AddPane();

						if (_paneHosts.Count > 1 && paneArgs.RightPaneNavPathParam is not null)
						{
							NavParamsRight = new()
							{
								NavPath = paneArgs.RightPaneNavPathParam,
								SelectItem = paneArgs.RightPaneSelectItemParam
							};
						}

						if (paneArgs.ShellPaneArrangement is not ShellPaneArrangement.None)
							ShellPaneArrangement = paneArgs.ShellPaneArrangement;
					}
				}
			}
			finally
			{
				_isRestoringSession = false;
			}

			TabBarItemParameter = BuildCurrentTabBarItemParameter();
		}

		private TabBarItemParameter BuildCurrentTabBarItemParameter(TabBarItemParameter? fallback = null)
		{
			var panes = new List<PaneTabGroupState>(_paneHosts.Count);
			foreach (var host in _paneHosts)
			{
				panes.Add(new PaneTabGroupState
				{
					TabPaths = host.GetTabPaths(),
					SelectedTabIndex = host.GetSelectedTabIndex(),
				});
			}

			var activeIdx = Math.Max(0, GetActiveHostIndex());
			var leftPath = ActivePane?.ShellViewModel?.WorkingDirectory
				?? ActivePane?.TabBarItemParameter?.NavigationParameter as string
				?? GetPane(0)?.TabBarItemParameter?.NavigationParameter as string
				?? fallback?.NavigationParameter as string;
			var rightPath = _paneHosts.Count >= 2
				? (GetPane(1)?.ShellViewModel?.WorkingDirectory ?? GetPane(1)?.TabBarItemParameter?.NavigationParameter as string)
				: null;

			return new TabBarItemParameter()
			{
				InitialPageType = typeof(ShellPanesPage),
				NavigationParameter = new PaneNavigationArguments()
				{
					LeftPaneNavPathParam = leftPath,
					RightPaneNavPathParam = rightPath,
					ShellPaneArrangement = ShellPaneArrangement,
					Panes = panes,
					ActivePaneIndex = activeIdx,
				}
			};
		}

		// Host & Pane Events

		private void Host_ShellPageCreated(object? sender, ModernShellPage page)
		{
			page.Loaded += Pane_Loaded;
		}

		private void Host_ShellPageDisposing(object? sender, ModernShellPage page)
		{
			page.Loaded -= Pane_Loaded;
			page.GotFocus -= Pane_GotFocus;
			page.RightTapped -= Pane_RightTapped;
			page.RemoveHandler(UIElement.PointerPressedEvent, _panePointerPressedHandler);
		}

		private void Host_ActiveShellPageChanged(object? sender, ModernShellPage page)
		{
			if (sender is PaneTabHost host && ReferenceEquals(host, GetActiveHost()))
				ActivePane = page;
			else
				ActivePane = page;
		}

		private void Host_PaneActivated(object? sender, PaneTabHost host)
		{
			if (host.ActiveShellPage is not null && !ReferenceEquals(ActivePane, host.ActiveShellPage))
				ActivePane = host.ActiveShellPage;
		}

		private void Host_ClosePaneRequested(object? sender, PaneTabHost host)
		{
			var index = _paneHosts.IndexOf(host);
			if (index >= 0)
				RemovePane(index);
		}

		private void Host_TabContentChanged(object? sender, (ModernShellPage Page, TabBarItemParameter Parameter) args)
		{
			if (ReferenceEquals(args.Page, ActivePane))
				Pane_ContentChanged(args.Page, args.Parameter);
		}

		public Task TabItemDragOver(object sender, DragEventArgs e)
		{
			return ActivePane?.TabItemDragOver(sender, e) ?? Task.CompletedTask;
		}

		public Task TabItemDrop(object sender, DragEventArgs e)
		{
			return ActivePane?.TabItemDrop(sender, e) ?? Task.CompletedTask;
		}

		private TabBarItem? _draggedTabItem;

		private void TabBar_TabDragStarted(object? sender, TabBarItem? draggedItem)
		{
			if (!IsCurrentInstance ||
				draggedItem is null ||
				_paneHosts.Count >= MaxPanes ||
				!IsMultiPaneAvailable)
				return;

			_draggedTabItem = draggedItem;
			TabDropOverlay.Visibility = Visibility.Visible;
		}

		private void TabBar_TabDragCompleted(object? sender, TabBarItem? draggedItem)
		{
			TabDropOverlay.Visibility = Visibility.Collapsed;
			HideDropIndicator();
			_indicatorInitialized = false;
			_draggedTabItem = null;
		}

		private SpriteVisual? _indicatorVisual;
		private RectangleClip? _indicatorClip;
		private bool _indicatorInitialized;

		private static readonly string[] _cornerProps =
			["TopLeftRadius", "TopRightRadius", "BottomRightRadius", "BottomLeftRadius"];

		[DynamicWindowsRuntimeCast(typeof(SolidColorBrush))]
		private SpriteVisual GetOrCreateIndicatorVisual()
		{
			if (_indicatorVisual is not null)
				return _indicatorVisual;

			var compositor = ElementCompositionPreview.GetElementVisual(TabDropOverlay).Compositor;
			var accent = ((SolidColorBrush)Application.Current.Resources["AccentFillColorDefaultBrush"]).Color;

			var sprite = compositor.CreateSpriteVisual();
			sprite.Brush = compositor.CreateColorBrush(accent);
			sprite.Opacity = 0f;
			sprite.AnchorPoint = new Vector2(0.5f, 0.5f);

			var clip = compositor.CreateRectangleClip();
			clip.StartAnimation("Right", BindToSize("X"));
			clip.StartAnimation("Bottom", BindToSize("Y"));
			sprite.Clip = clip;
			_indicatorClip = clip;

			if (new UISettings().AnimationsEnabled)
			{
				var anims = compositor.CreateImplicitAnimationCollection();
				anims["Offset"] = Tween(compositor.CreateVector3KeyFrameAnimation(), "Offset", 180);
				anims["Size"] = Tween(compositor.CreateVector2KeyFrameAnimation(), "Size", 180);
				anims["Opacity"] = Tween(compositor.CreateScalarKeyFrameAnimation(), "Opacity", 120);
				sprite.ImplicitAnimations = anims;

				var clipAnims = compositor.CreateImplicitAnimationCollection();
				foreach (var corner in _cornerProps)
					clipAnims[corner] = Tween(compositor.CreateVector2KeyFrameAnimation(), corner, 180);
				clip.ImplicitAnimations = clipAnims;
			}

			ElementCompositionPreview.SetElementChildVisual(TabDropOverlay, sprite);
			_indicatorVisual = sprite;
			return sprite;

			ExpressionAnimation BindToSize(string axis)
			{
				var anim = compositor.CreateExpressionAnimation($"v.Size.{axis}");
				anim.SetReferenceParameter("v", sprite);
				return anim;
			}

			static T Tween<T>(T anim, string target, int durationMs) where T : KeyFrameAnimation
			{
				anim.InsertExpressionKeyFrame(1f, "this.FinalValue");
				anim.Target = target;
				anim.Duration = TimeSpan.FromMilliseconds(durationMs);
				return anim;
			}
		}

		private void HideDropIndicator()
		{
			if (_indicatorVisual is not null)
				_indicatorVisual.Opacity = 0f;
		}

		private void ApplyZoneCorners(PaneDropZone zone)
		{
			if (_indicatorClip is null)
				return;

			var (tl, tr, br, bl) = zone switch
			{
				PaneDropZone.Left => (8f, 0f, 0f, 8f),
				PaneDropZone.Right => (0f, 8f, 8f, 0f),
				PaneDropZone.Top => (8f, 8f, 0f, 0f),
				_ => (0f, 0f, 8f, 8f),
			};
			_indicatorClip.TopLeftRadius = new Vector2(tl);
			_indicatorClip.TopRightRadius = new Vector2(tr);
			_indicatorClip.BottomRightRadius = new Vector2(br);
			_indicatorClip.BottomLeftRadius = new Vector2(bl);
		}

		private enum PaneDropZone { None, Left, Top, Right, Bottom }

		private PaneDropZone GetDropZone(DragEventArgs e)
		{
			var w = TabDropOverlay.ActualWidth;
			var h = TabDropOverlay.ActualHeight;
			if (w <= 0 || h <= 0)
				return PaneDropZone.None;

			var pos = e.GetPosition(TabDropOverlay);
			var nx = pos.X / w;
			var ny = pos.Y / h;

			if (ny < nx && ny < 1 - nx)
				return PaneDropZone.Top;
			if (ny > nx && ny > 1 - nx)
				return PaneDropZone.Bottom;
			return ny > nx ? PaneDropZone.Left : PaneDropZone.Right;
		}

		private void TabDropOverlay_DragOver(object sender, DragEventArgs e)
		{
			e.Handled = true;

			if (!e.DataView.Properties.ContainsKey(BaseTabBar.TabPathIdentifier))
			{
				HideDropIndicator();
				return;
			}

			var zone = GetDropZone(e);
			if (zone is PaneDropZone.None)
			{
				HideDropIndicator();
				e.AcceptedOperation = DataPackageOperation.None;
				return;
			}

			var w = (float)TabDropOverlay.ActualWidth;
			var h = (float)TabDropOverlay.ActualHeight;
			var vertical = zone is PaneDropZone.Left or PaneDropZone.Right;
			var size = vertical ? new Vector2(w / 2, h) : new Vector2(w, h / 2);
			var offset = zone switch
			{
				PaneDropZone.Left => new Vector3(w / 4, h / 2, 0),
				PaneDropZone.Right => new Vector3(3 * w / 4, h / 2, 0),
				PaneDropZone.Top => new Vector3(w / 2, h / 4, 0),
				_ => new Vector3(w / 2, 3 * h / 4, 0),
			};

			var visual = GetOrCreateIndicatorVisual();

			if (!_indicatorInitialized)
			{
				var cursor = e.GetPosition(TabDropOverlay);
				var visualAnims = visual.ImplicitAnimations;
				var clipAnims = _indicatorClip!.ImplicitAnimations;
				visual.ImplicitAnimations = null;
				_indicatorClip.ImplicitAnimations = null;
				visual.Offset = new Vector3((float)cursor.X, (float)cursor.Y, 0);
				visual.Size = Vector2.Zero;
				_indicatorClip.TopLeftRadius = _indicatorClip.TopRightRadius =
					_indicatorClip.BottomRightRadius = _indicatorClip.BottomLeftRadius = Vector2.Zero;
				visual.ImplicitAnimations = visualAnims;
				_indicatorClip.ImplicitAnimations = clipAnims;
				_indicatorInitialized = true;
			}

			ApplyZoneCorners(zone);
			visual.Offset = offset;
			visual.Size = size;
			visual.Opacity = 0.35f;

			e.AcceptedOperation = DataPackageOperation.Move;
			e.DragUIOverride.Caption = (vertical
				? Strings.AddVerticalPaneDescription
				: Strings.SplitPaneHorizontallyDescription).GetLocalizedResource();
			e.DragUIOverride.IsCaptionVisible = true;
			e.DragUIOverride.IsGlyphVisible = false;
		}

		private void TabDropOverlay_DragLeave(object sender, DragEventArgs e)
			=> HideDropIndicator();

		private void TabDropOverlay_Drop(object sender, DragEventArgs e)
		{
			HideDropIndicator();

			if (!e.DataView.Properties.TryGetValue(BaseTabBar.TabPathIdentifier, out var raw) ||
				raw is not string serialized)
				return;

			var zone = GetDropZone(e);
			if (zone is PaneDropZone.None)
				return;

			TabBarItemParameter tabArgs;
			try
			{
				tabArgs = TabBarItemParameter.Deserialize(serialized);
			}
			catch (JsonException)
			{
				return;
			}

			var draggedPath = (tabArgs.NavigationParameter as PaneNavigationArguments)?.LeftPaneNavPathParam
				?? tabArgs.NavigationParameter as string
				?? string.Empty;
			var arrangement = zone is PaneDropZone.Left or PaneDropZone.Right
				? ShellPaneArrangement.Vertical
				: ShellPaneArrangement.Horizontal;

			AddNewPane(draggedPath, arrangement);

			if (!ReferenceEquals(_draggedTabItem?.TabItemContent, this))
				AppRuntimeCompat.SetLocalSetting(BaseTabBar.TabDropHandledIdentifier, true);
		}

		private void MainWindow_SizeChanged(object sender, WindowSizeChangedEventArgs e)
		{
			WindowIsCompact = MainWindow.Instance.Bounds.Width <= Constants.UI.MultiplePaneWidthThreshold;
		}

		[DynamicWindowsRuntimeCast(typeof(UIElement))]
		private void Pane_Loaded(object sender, RoutedEventArgs e)
		{
			if (sender is UIElement element)
			{
				element.GotFocus -= Pane_GotFocus;
				element.RightTapped -= Pane_RightTapped;
				element.RemoveHandler(UIElement.PointerPressedEvent, _panePointerPressedHandler);

				element.GotFocus += Pane_GotFocus;
				element.RightTapped += Pane_RightTapped;
				element.AddHandler(UIElement.PointerPressedEvent, _panePointerPressedHandler, true);
			}
		}

		private void Pane_ContentChanged(object? sender, TabBarItemParameter e)
		{
			if (_isRestoringSession)
				return;

			TabBarItemParameter = BuildCurrentTabBarItemParameter(e);

			if (MainPageViewModel.AppInstances.Count > 0)
				AppLifecycleHelper.SaveSessionTabs();
		}

		[DynamicWindowsRuntimeCast(typeof(UIElement))]
		[DynamicWindowsRuntimeCast(typeof(ButtonBase))]
		[DynamicWindowsRuntimeCast(typeof(DependencyObject))]
		private void Pane_PointerPressed(object sender, PointerRoutedEventArgs e)
		{
			if ((e.OriginalSource as DependencyObject)?.FindAscendantOrSelf<ButtonBase>() is not null)
				return;

			if (((IsMultiPaneActive && sender != ActivePane) || e.Pointer.PointerDeviceType == PointerDeviceType.Touch) && sender is IShellPage shellPage && shellPage.SlimContentPage is not ColumnsLayoutPage)
				(sender as UIElement)?.Focus(FocusState.Pointer);
		}

		private void Pane_GotFocus(object sender, RoutedEventArgs e)
		{
			if (sender is not IShellPage focusedPage)
				return;

			foreach (var pane in GetPanes())
			{
				if (!ReferenceEquals(pane, focusedPage) && (pane.SlimContentPage?.IsItemSelected ?? false))
				{
					pane.SlimContentPage.LockPreviewPaneContent = true;
					pane.SlimContentPage.ItemManipulationModel.ClearSelection();
					pane.SlimContentPage.LockPreviewPaneContent = false;
				}
			}

			if (!ReferenceEquals(ActivePane, focusedPage))
				ActivePane = focusedPage;
		}

		[DynamicWindowsRuntimeCast(typeof(UIElement))]
		private void Pane_RightTapped(object sender, RoutedEventArgs e)
		{
			if (sender is IShellPage shellPage && shellPage.SlimContentPage is not ColumnsLayoutPage)
			{
				if (!ReferenceEquals(ActivePane, shellPage))
					ActivePane = shellPage;

				((UIElement)sender).Focus(FocusState.Programmatic);
			}
		}

		private void Sizer_Loaded(object sender, RoutedEventArgs e)
		{
			if (sender is GridSplitter sizer)
			{
				sizer.ChangeCursor(
					InputSystemCursor.Create(
						sizer.ResizeDirection == GridResizeDirection.Columns
							? InputSystemCursorShape.SizeWestEast
							: InputSystemCursorShape.SizeNorthSouth));
			}
		}

		private void Sizer_OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
		{
			foreach (var def in RootGrid.ColumnDefinitions.Where((_, idx) => idx % 2 == 0))
				def.Width = new GridLength(1, GridUnitType.Star);

			foreach (var def in RootGrid.RowDefinitions.Where((_, idx) => idx % 2 == 0))
				def.Height = new GridLength(1, GridUnitType.Star);
		}

		private void Sizer_ManipulationStarted(object sender, ManipulationStartedRoutedEventArgs e)
		{
			if (sender is GridSplitter sizer)
			{
				this.ChangeCursor(
					InputSystemCursor.Create(
						sizer.ResizeDirection == GridResizeDirection.Columns
							? InputSystemCursorShape.SizeWestEast
							: InputSystemCursorShape.SizeNorthSouth));
			}
		}

		private void Sizer_ManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e)
		{
			this.ChangeCursor(InputSystemCursor.Create(InputSystemCursorShape.Arrow));
		}

		private void NotifyPropertyChanged([CallerMemberName] string propertyName = "")
		{
			PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
		}

		// Disposer

		public void Dispose()
		{
			App.Logger.LogInformation($"ShellPanesPage.Dispose: PaneCount={GetPaneCount()}, ActivePane={LogPathHelper.RedactPath(ActivePane?.TabBarItemParameter?.NavigationParameter?.ToString())}");

			TabBar.TabDragStarted -= TabBar_TabDragStarted;
			TabBar.TabDragCompleted -= TabBar_TabDragCompleted;

			MainWindow.Instance.SizeChanged -= MainWindow_SizeChanged;

			for (int i = _paneHosts.Count - 1; i >= 0; i--)
				DisposeAndRemovePaneHost(i);

			ClearSplitters();

			_ActivePane = null;
			RootGrid.Children.Clear();
			RootGrid.RowDefinitions.Clear();
			RootGrid.ColumnDefinitions.Clear();
		}
	}
}
