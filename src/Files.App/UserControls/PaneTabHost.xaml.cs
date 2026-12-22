// Copyright (c) Files Community
// Licensed under the MIT License.

using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace Files.App.UserControls
{
	public sealed class PaneTabEntry
	{
		public ModernShellPage ShellPage { get; }
		public Border TabRoot { get; }
		public FontIcon Icon { get; }
		public TextBlock TitleText { get; }
		public Button CloseButton { get; }

		public string Title
		{
			get => TitleText.Text;
			set => TitleText.Text = value;
		}

		public string ToolTipPath
		{
			get => ToolTipService.GetToolTip(TabRoot) as string ?? string.Empty;
			set => ToolTipService.SetToolTip(TabRoot, value);
		}

		public PaneTabEntry(ModernShellPage shellPage, Border tabRoot, FontIcon icon, TextBlock titleText, Button closeButton)
		{
			ShellPage = shellPage;
			TabRoot = tabRoot;
			Icon = icon;
			TitleText = titleText;
			CloseButton = closeButton;
		}
	}

	public sealed partial class PaneTabHost : UserControl, IDisposable
	{
		private readonly IShellPanesPage _paneHolder;
		private readonly List<PaneTabEntry> _tabs = [];
		private PaneTabEntry? _selectedTab;
		private bool _isActivePane;
		private bool _isMultiPane;

		public ModernShellPage? ActiveShellPage => _selectedTab?.ShellPage;
		public IReadOnlyList<PaneTabEntry> Tabs => _tabs;
		public int TabCount => _tabs.Count;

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
			UpdateTabVisuals();
		}

		public ModernShellPage AddTab(string? navPath = null, string? selectItem = null, bool activate = true)
		{
			var targetPath = string.IsNullOrEmpty(navPath) ? "Home" : navPath;
			var page = new ModernShellPage() { PaneHolder = _paneHolder };
			page.ContentChanged += Page_ContentChanged;

			var entry = CreateTabVisual(page, targetPath);
			_tabs.Add(entry);
			TabsStackPanel.Children.Add(entry.TabRoot);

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

			UpdateTabVisuals();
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
			if (!_tabs.Contains(entry))
				return;

			var changed = !ReferenceEquals(_selectedTab, entry);
			_selectedTab = entry;

			foreach (var tab in _tabs)
				tab.ShellPage.Visibility = ReferenceEquals(tab, entry) ? Visibility.Visible : Visibility.Collapsed;

			UpdateTabVisuals();

			if (changed)
				ActiveShellPageChanged?.Invoke(this, entry.ShellPage);

			if (raisePaneActivated)
				PaneActivated?.Invoke(this, this);
		}

		public void SelectNextTab()
		{
			if (_tabs.Count <= 1 || _selectedTab is null)
				return;

			var index = _tabs.IndexOf(_selectedTab);
			SelectTab(_tabs[(index + 1) % _tabs.Count]);
		}

		public void SelectPreviousTab()
		{
			if (_tabs.Count <= 1 || _selectedTab is null)
				return;

			var index = _tabs.IndexOf(_selectedTab);
			SelectTab(_tabs[(index - 1 + _tabs.Count) % _tabs.Count]);
		}

		public bool SelectTabByIndex(int index)
		{
			if (index < 0 || index >= _tabs.Count)
				return false;

			SelectTab(_tabs[index]);
			return true;
		}

		public bool CloseActiveTab()
		{
			return _selectedTab is not null && CloseTab(_selectedTab);
		}

		public bool CloseTab(PaneTabEntry entry)
		{
			var index = _tabs.IndexOf(entry);
			if (index < 0)
				return false;

			if (_tabs.Count == 1)
			{
				if (_isMultiPane)
				{
					ClosePaneRequested?.Invoke(this, this);
					return true;
				}

				return false;
			}

			var wasSelected = ReferenceEquals(_selectedTab, entry);
			_tabs.RemoveAt(index);
			TabsStackPanel.Children.Remove(entry.TabRoot);
			ContentHost.Children.Remove(entry.ShellPage);

			entry.ShellPage.ContentChanged -= Page_ContentChanged;
			ShellPageDisposing?.Invoke(this, entry.ShellPage);
			entry.ShellPage.Dispose();

			if (wasSelected)
			{
				var nextIndex = Math.Min(index, _tabs.Count - 1);
				_selectedTab = null;
				SelectTab(_tabs[nextIndex]);
			}
			else
			{
				UpdateTabVisuals();
			}

			return true;
		}

		public bool ContainsShellPage(IShellPage? shellPage)
		{
			return shellPage is not null && _tabs.Any(t => ReferenceEquals(t.ShellPage, shellPage));
		}

		public IEnumerable<ModernShellPage> GetAllShellPages()
		{
			return _tabs.Select(t => t.ShellPage);
		}

		private PaneTabEntry CreateTabVisual(ModernShellPage page, string initialPath)
		{
			var icon = new FontIcon
			{
				FontSize = 12,
				Glyph = IsHomePath(initialPath) ? "\uE80F" : "\uE8B7",
				VerticalAlignment = VerticalAlignment.Center
			};

			var title = new TextBlock
			{
				Text = FormatTabTitle(initialPath),
				FontSize = 12,
				MaxWidth = 140,
				TextTrimming = TextTrimming.CharacterEllipsis,
				VerticalAlignment = VerticalAlignment.Center
			};

			var closeBtn = new Button
			{
				Width = 18,
				Height = 18,
				Padding = new Thickness(0),
				Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
				BorderThickness = new Thickness(0),
				IsTabStop = false,
				VerticalAlignment = VerticalAlignment.Center,
				Content = new FontIcon { FontSize = 9, Glyph = "\uE711" }
			};

			var row = new StackPanel
			{
				Orientation = Orientation.Horizontal,
				Spacing = 6,
				VerticalAlignment = VerticalAlignment.Center
			};
			row.Children.Add(icon);
			row.Children.Add(title);
			row.Children.Add(closeBtn);

			var border = new Border
			{
				Padding = new Thickness(8, 2, 4, 2),
				Height = 26,
				CornerRadius = new CornerRadius(4),
				BorderThickness = new Thickness(1),
				Child = row
			};

			var entry = new PaneTabEntry(page, border, icon, title, closeBtn);
			entry.ToolTipPath = initialPath;

			border.PointerPressed += (_, e) =>
			{
				var point = e.GetCurrentPoint(border);
				if (point.Properties.IsMiddleButtonPressed)
				{
					e.Handled = true;
					CloseTab(entry);
					return;
				}

				if (point.Properties.IsLeftButtonPressed)
				{
					SelectTab(entry, raisePaneActivated: true);
					e.Handled = true;
				}
			};

			closeBtn.Click += (_, _) => CloseTab(entry);

			return entry;
		}

		private void Page_ContentChanged(object? sender, TabBarItemParameter e)
		{
			if (sender is not ModernShellPage page)
				return;

			var entry = _tabs.FirstOrDefault(t => ReferenceEquals(t.ShellPage, page));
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
			entry.Icon.Glyph = IsHomePath(displayPath) ? "\uE80F" : "\uE8B7";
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

		private void UpdateTabVisuals()
		{
			var activeBg = Application.Current.Resources["ControlFillColorDefaultBrush"] as Brush;
			var activeBorder = Application.Current.Resources["ControlStrokeColorDefaultBrush"] as Brush;
			var inactiveBg = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
			var inactiveBorder = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
			var showClose = _tabs.Count > 1 || _isMultiPane;

			foreach (var tab in _tabs)
			{
				var selected = ReferenceEquals(tab, _selectedTab);
				tab.TabRoot.Background = selected ? activeBg : inactiveBg;
				tab.TabRoot.BorderBrush = selected ? activeBorder : inactiveBorder;
				tab.TitleText.FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
				tab.CloseButton.Visibility = showClose ? Visibility.Visible : Visibility.Collapsed;
			}
		}

		private void UpdateHostBorderVisual()
		{
			if (_isMultiPane && _isActivePane)
			{
				HostBorder.BorderBrush = Application.Current.Resources["AccentFillColorDefaultBrush"] as Brush;
				HostBorder.BorderThickness = new Thickness(1.5);
			}
			else
			{
				HostBorder.BorderBrush = Application.Current.Resources["CardStrokeColorDefaultBrush"] as Brush;
				HostBorder.BorderThickness = new Thickness(1);
			}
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

		private void TabStripGrid_PointerPressed(object sender, PointerRoutedEventArgs e)
		{
			PaneActivated?.Invoke(this, this);
		}

		private void TabScrollViewer_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
		{
			var delta = e.GetCurrentPoint(TabScrollViewer).Properties.MouseWheelDelta;
			TabScrollViewer.ChangeView(TabScrollViewer.HorizontalOffset - delta, null, null);
			e.Handled = true;
		}

		public void Dispose()
		{
			foreach (var tab in _tabs)
			{
				tab.ShellPage.ContentChanged -= Page_ContentChanged;
				ShellPageDisposing?.Invoke(this, tab.ShellPage);
				tab.ShellPage.Dispose();
			}

			_tabs.Clear();
			_selectedTab = null;
			TabsStackPanel.Children.Clear();
			ContentHost.Children.Clear();
		}
	}
}
