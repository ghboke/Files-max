// Copyright (c) Files Community
// Licensed under the MIT License.

using CommunityToolkit.WinUI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WinRT;

namespace Files.App.UserControls
{
	public sealed partial class PaneTabEntry : ObservableObject
	{
		public ModernShellPage ShellPage { get; }

		private string _title;
		public string Title
		{
			get => _title;
			set => SetProperty(ref _title, value);
		}

		private string _toolTipPath;
		public string ToolTipPath
		{
			get => _toolTipPath;
			set => SetProperty(ref _toolTipPath, value);
		}

		private IconSource? _iconSource;
		public IconSource? IconSource
		{
			get => _iconSource;
			set => SetProperty(ref _iconSource, value);
		}

		private bool _isClosable = true;
		public bool IsClosable
		{
			get => _isClosable;
			set => SetProperty(ref _isClosable, value);
		}

		public PaneTabEntry(ModernShellPage shellPage, string title, string toolTipPath, IconSource iconSource)
		{
			ShellPage = shellPage;
			_title = title;
			_toolTipPath = toolTipPath;
			_iconSource = iconSource;
		}
	}

	public sealed partial class PaneTabHost : UserControl, IDisposable
	{
		private readonly IShellPanesPage _paneHolder;
		private PaneTabEntry? _selectedTab;
		private bool _isActivePane;
		private bool _isMultiPane;
		private bool _isUpdatingSelection;

		public ObservableCollection<PaneTabEntry> Tabs { get; } = [];
		public ModernShellPage? ActiveShellPage => _selectedTab?.ShellPage;
		public int TabCount => Tabs.Count;

		public event EventHandler<ModernShellPage>? ActiveShellPageChanged;
		public event EventHandler<PaneTabHost>? PaneActivated;
		public event EventHandler<PaneTabHost>? ClosePaneRequested;
		public event EventHandler<(ModernShellPage Page, TabBarItemParameter Parameter)>? TabContentChanged;
		public event EventHandler<ModernShellPage>? ShellPageCreated;
		public event EventHandler<ModernShellPage>? ShellPageDisposing;

		public PaneTabHost(IShellPanesPage paneHolder)
		{
			_paneHolder = paneHolder;
			InitializeComponent();
		}

		public void SetPaneState(bool isActivePane, bool isMultiPane)
		{
			_isActivePane = isActivePane;
			_isMultiPane = isMultiPane;
			ClosePaneButton.Visibility = isMultiPane ? Visibility.Visible : Visibility.Collapsed;
			UpdateHostBorderVisual();
			UpdateClosableState();
		}

		public ModernShellPage AddTab(string? navPath = null, string? selectItem = null, bool activate = true)
		{
			var targetPath = string.IsNullOrEmpty(navPath) ? "Home" : navPath;
			var page = new ModernShellPage() { PaneHolder = _paneHolder };
			page.ContentChanged += Page_ContentChanged;

			var entry = new PaneTabEntry(
				page,
				FormatTabTitle(targetPath),
				targetPath,
				CreateIconSource(targetPath));

			Tabs.Add(entry);

			page.Visibility = Visibility.Collapsed;
			ContentHost.Children.Add(page);

			ShellPageCreated?.Invoke(this, page);

			page.NavParams = new NavigationParams
			{
				NavPath = targetPath,
				SelectItem = selectItem
			};

			if (activate || _selectedTab is null)
				SelectTab(entry, raisePaneActivated: activate);

			UpdateClosableState();
			return page;
		}

		public void NavigateActiveTab(NavigationParams navParams)
		{
			if (_selectedTab is null)
			{
				AddTab(navParams.NavPath, navParams.SelectItem, activate: true);
				return;
			}

			_selectedTab.ShellPage.NavParams = navParams;
			UpdateTabHeader(_selectedTab, navParams.NavPath);
		}

		public void SelectTab(PaneTabEntry entry, bool raisePaneActivated = true)
		{
			if (!Tabs.Contains(entry))
				return;

			var changed = !ReferenceEquals(_selectedTab, entry);
			_selectedTab = entry;

			if (!ReferenceEquals(PaneTabView.SelectedItem, entry))
			{
				_isUpdatingSelection = true;
				try
				{
					PaneTabView.SelectedItem = entry;
				}
				finally
				{
					_isUpdatingSelection = false;
				}
			}

			foreach (var tab in Tabs)
				tab.ShellPage.Visibility = ReferenceEquals(tab, entry) ? Visibility.Visible : Visibility.Collapsed;

			if (changed)
				ActiveShellPageChanged?.Invoke(this, entry.ShellPage);

			if (raisePaneActivated)
				PaneActivated?.Invoke(this, this);
		}

		public void SelectNextTab()
		{
			if (Tabs.Count <= 1 || _selectedTab is null)
				return;

			var index = Tabs.IndexOf(_selectedTab);
			SelectTab(Tabs[(index + 1) % Tabs.Count]);
		}

		public void SelectPreviousTab()
		{
			if (Tabs.Count <= 1 || _selectedTab is null)
				return;

			var index = Tabs.IndexOf(_selectedTab);
			SelectTab(Tabs[(index - 1 + Tabs.Count) % Tabs.Count]);
		}

		public bool SelectTabByIndex(int index)
		{
			if (index < 0 || index >= Tabs.Count)
				return false;

			SelectTab(Tabs[index]);
			return true;
		}

		public bool CloseActiveTab()
		{
			return _selectedTab is not null && CloseTab(_selectedTab);
		}

		public bool CloseTab(PaneTabEntry entry)
		{
			var index = Tabs.IndexOf(entry);
			if (index < 0)
				return false;

			if (Tabs.Count == 1)
			{
				if (_isMultiPane)
				{
					ClosePaneRequested?.Invoke(this, this);
					return true;
				}

				return false;
			}

			var wasSelected = ReferenceEquals(_selectedTab, entry);

			_isUpdatingSelection = true;
			try
			{
				Tabs.RemoveAt(index);
			}
			finally
			{
				_isUpdatingSelection = false;
			}

			ContentHost.Children.Remove(entry.ShellPage);

			entry.ShellPage.ContentChanged -= Page_ContentChanged;
			ShellPageDisposing?.Invoke(this, entry.ShellPage);
			entry.ShellPage.Dispose();

			if (wasSelected)
			{
				var nextIndex = Math.Min(index, Tabs.Count - 1);
				_selectedTab = null;
				SelectTab(Tabs[nextIndex]);
			}

			UpdateClosableState();
			return true;
		}

		public bool ContainsShellPage(IShellPage? shellPage)
		{
			return shellPage is not null && Tabs.Any(t => ReferenceEquals(t.ShellPage, shellPage));
		}

		public IEnumerable<ModernShellPage> GetAllShellPages()
		{
			return Tabs.Select(t => t.ShellPage);
		}

		public List<string> GetTabPaths()
		{
			var paths = new List<string>(Tabs.Count);
			foreach (var tab in Tabs)
			{
				var path = tab.ShellPage.ShellViewModel?.WorkingDirectory
					?? tab.ShellPage.TabBarItemParameter?.NavigationParameter as string
					?? tab.ToolTipPath;
				paths.Add(string.IsNullOrEmpty(path) ? "Home" : path);
			}
			return paths;
		}

		public int GetSelectedTabIndex()
		{
			if (_selectedTab is null)
				return 0;
			var idx = Tabs.IndexOf(_selectedTab);
			return idx >= 0 ? idx : 0;
		}

		public void RestoreTabs(IReadOnlyList<string> tabPaths, int selectedIndex)
		{
			if (tabPaths.Count == 0)
				return;

			// Reuse the first existing tab if present, then add any extra tabs
			if (Tabs.Count > 0)
			{
				// Dispose extra existing tabs if any
				for (int i = Tabs.Count - 1; i >= 1; i--)
				{
					var extra = Tabs[i];
					Tabs.RemoveAt(i);
					ContentHost.Children.Remove(extra.ShellPage);
					extra.ShellPage.ContentChanged -= Page_ContentChanged;
					ShellPageDisposing?.Invoke(this, extra.ShellPage);
					extra.ShellPage.Dispose();
				}

				NavigateActiveTab(new NavigationParams { NavPath = tabPaths[0] });
			}
			else
			{
				AddTab(tabPaths[0], activate: true);
			}

			for (int i = 1; i < tabPaths.Count; i++)
				AddTab(tabPaths[i], activate: false);

			var targetIdx = Math.Clamp(selectedIndex, 0, Tabs.Count - 1);
			SelectTab(Tabs[targetIdx], raisePaneActivated: false);
			UpdateClosableState();
		}

		private void Page_ContentChanged(object? sender, TabBarItemParameter e)
		{
			if (sender is not ModernShellPage page)
				return;

			var entry = Tabs.FirstOrDefault(t => ReferenceEquals(t.ShellPage, page));
			if (entry is not null)
			{
				var path = e?.NavigationParameter as string ?? page.ShellViewModel?.WorkingDirectory;
				UpdateTabHeader(entry, path);
			}

			TabContentChanged?.Invoke(this, (page, e!));
		}

		private static void UpdateTabHeader(PaneTabEntry entry, string? path)
		{
			var displayPath = string.IsNullOrEmpty(path) ? "Home" : path;
			entry.Title = FormatTabTitle(displayPath);
			entry.ToolTipPath = displayPath;
			entry.IconSource = CreateIconSource(displayPath);
		}

		private static FontIconSource CreateIconSource(string? path)
		{
			return new FontIconSource
			{
				Glyph = IsHomePath(path) ? "\uE80F" : "\uE8B7"
			};
		}

		private static bool IsHomePath(string? path)
		{
			return string.IsNullOrEmpty(path) || path.Equals("Home", StringComparison.OrdinalIgnoreCase);
		}

		private static string FormatTabTitle(string? path)
		{
			if (IsHomePath(path))
				return Strings.Home.GetLocalizedResource();

			var trimmed = path!.TrimEnd('\\', '/');
			if (trimmed.Length <= 3 && trimmed.EndsWith(':'))
				return trimmed + "\\";

			var name = System.IO.Path.GetFileName(trimmed);
			return string.IsNullOrEmpty(name) ? path : name;
		}

		private void UpdateClosableState()
		{
			var closable = Tabs.Count > 1 || _isMultiPane;
			foreach (var tab in Tabs)
				tab.IsClosable = closable;
		}

		private void UpdateHostBorderVisual()
		{
			ActiveBorderOverlay.Opacity = (_isMultiPane && _isActivePane) ? 1 : 0;
		}

		[DynamicWindowsRuntimeCast(typeof(TabViewItem))]
		[DynamicWindowsRuntimeCast(typeof(ContentControl))]
		private void TabViewItem_Loaded(object sender, RoutedEventArgs e)
		{
			if (sender is TabViewItem tvi && tvi.FindDescendant("IconControl") is ContentControl control)
			{
				control.Content = tvi.IconSource?.CreateIconElement();
				tvi.RegisterPropertyChangedCallback(TabViewItem.IconSourceProperty, (s, _) =>
				{
					if (s is TabViewItem tabViewItem && tabViewItem.FindDescendant("IconControl") is ContentControl iconControl)
						iconControl.Content = tabViewItem.IconSource?.CreateIconElement();
				});
			}
		}

		private void TabViewItem_PointerPressed(object sender, PointerRoutedEventArgs e)
		{
			PaneActivated?.Invoke(this, this);
		}

		private void PaneTabView_SelectionChanged(object sender, SelectionChangedEventArgs e)
		{
			if (_isUpdatingSelection)
				return;

			if (PaneTabView.SelectedItem is PaneTabEntry entry)
				SelectTab(entry, raisePaneActivated: true);
		}

		private void PaneTabView_TabCloseRequested(TabView sender, TabViewTabCloseRequestedEventArgs args)
		{
			if (args.Item is PaneTabEntry entry)
				DispatcherQueue.TryEnqueue(() => CloseTab(entry));
		}

		private void PaneTabView_PointerPressed(object sender, PointerRoutedEventArgs e)
		{
			PaneActivated?.Invoke(this, this);
		}

		private void AddTabButton_Click(object sender, RoutedEventArgs e)
		{
			var currentPath = ActiveShellPage?.ShellViewModel?.WorkingDirectory
				?? ActiveShellPage?.TabBarItemParameter?.NavigationParameter as string
				?? "Home";
			AddTab(currentPath, activate: true);
		}

		private void ClosePaneButton_Click(object sender, RoutedEventArgs e)
		{
			ClosePaneRequested?.Invoke(this, this);
		}

		public void Dispose()
		{
			foreach (var tab in Tabs)
			{
				tab.ShellPage.ContentChanged -= Page_ContentChanged;
				ShellPageDisposing?.Invoke(this, tab.ShellPage);
				tab.ShellPage.Dispose();
			}

			Tabs.Clear();
			_selectedTab = null;
			ContentHost.Children.Clear();
		}
	}
}
