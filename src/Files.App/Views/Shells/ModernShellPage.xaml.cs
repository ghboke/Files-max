// Copyright (c) Files Community
// Licensed under the MIT License.

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using System.IO;
using Windows.System;

namespace Files.App.Views.Shells
{
	public sealed partial class ModernShellPage : BaseShellPage
	{
		protected override Frame ItemDisplay
			=> ItemDisplayFrame;

		private NavigationInteractionTracker _navigationInteractionTracker;

		private NavigationParams? _NavParams;
		public NavigationParams? NavParams
		{
			get => _NavParams;
			set
			{
				if (value != _NavParams)
				{
					_NavParams = value;

					if (IsLoaded)
						OnNavigationParamsChanged();
				}
			}
		}

		public ModernShellPage() : base(new CurrentInstanceViewModel())
		{
			InitializeComponent();

			ShellViewModel = new ShellViewModel(InstanceViewModel.FolderSettings);
			ShellViewModel.WorkingDirectoryModified += ViewModel_WorkingDirectoryModified;
			ShellViewModel.ItemLoadStatusChanged += FilesystemViewModel_ItemLoadStatusChanged;
			ShellViewModel.DirectoryInfoUpdated += FilesystemViewModel_DirectoryInfoUpdated;
			ShellViewModel.PageTypeUpdated += FilesystemViewModel_PageTypeUpdated;
			ShellViewModel.OnSelectionRequestedEvent += FilesystemViewModel_OnSelectionRequestedEvent;
			ShellViewModel.GitDirectoryUpdated += FilesystemViewModel_GitDirectoryUpdated;
			ShellViewModel.FocusFilterHeader += ShellViewModel_FocusFilterHeader;

			ToolbarViewModel.PathControlDisplayText = Strings.Home.GetLocalizedResource();
			ToolbarViewModel.RefreshWidgetsRequested += ModernShellPage_RefreshWidgetsRequested;

			ContentChanged += ModernShellPage_ContentChanged;

			_navigationInteractionTracker = new NavigationInteractionTracker(this, BackIcon, ForwardIcon);
			_navigationInteractionTracker.NavigationRequested += OverscrollNavigationRequested;
		}

		private async void ShellViewModel_FocusFilterHeader(object? sender, EventArgs e)
		{
			// Delay to ensure the UI is ready for focus
			await Task.Delay(100);
			if (FilterTextBox?.IsLoaded ?? false)
				FilterTextBox.Focus(FocusState.Programmatic);
		}

		private void ModernShellPage_RefreshWidgetsRequested(object? sender, EventArgs e)
		{
			if (ItemDisplayFrame?.Content is HomePage currentPage)
				currentPage.ViewModel.RefreshWidgetList();
		}

		private void ModernShellPage_ContentChanged(object? sender, TabBarItemParameter e)
		{
			UpdateStatusBarProperties();
			NotifyPropertyChanged(nameof(IsStatusBarVisible));
		}

		private void UpdateStatusBarProperties()
		{
			var contentPage = SlimContentPage is ColumnsLayoutPage columnsLayoutPage
				? columnsLayoutPage.ActiveColumnShellPage?.SlimContentPage
				: SlimContentPage;

			StatusBar.StatusBarViewModel = contentPage?.StatusBarViewModel;
			StatusBar.SelectedItemsPropertiesViewModel = contentPage?.SelectedItemsPropertiesViewModel;

			// The view model's own triggers can all fire before this page's content is
			// assigned (e.g. restoring a session inside an archive), so re-evaluate the
			// ZIP encoding selector once the content page is wired up
			_ = contentPage?.StatusBarViewModel.UpdateZipEncodingStateAsync();
		}

		protected override void OnNavigatedTo(NavigationEventArgs eventArgs)
		{
			base.OnNavigatedTo(eventArgs);

			if (eventArgs.Parameter is string navPath)
				NavParams = new NavigationParams { NavPath = navPath };
			else if (eventArgs.Parameter is NavigationParams navParams)
				NavParams = navParams;
		}

		private NavigationArguments? _currentNavArgs;
		private bool _hasInPlaceNavSinceFrameNav;
		private int _inPlaceChromeSeq;

		private static bool IsInPlaceLayoutType(Type? pageType)
			=> pageType == typeof(DetailsLayoutPage) || pageType == typeof(GridLayoutPage);

		private void ExecuteInPlaceNavigation(BaseLayoutPage currentPage, NavigationArguments args)
		{
			_currentNavArgs = args;
			_hasInPlaceNavSinceFrameNav = true;
			var seq = ++_inPlaceChromeSeq;

			// Start directory navigation / enumeration first so the file list renders before secondary chrome updates
			currentPage.NavigateInPlace(args);

			if (args.IsSearchResultPage == false)
				ShellViewModel!.IsSearchResults = false;

			_navigationInteractionTracker.CanNavigateBackward = CanNavigateBackward;
			_navigationInteractionTracker.CanNavigateForward = CanNavigateForward;

			// Defer non-critical chrome updates (tab title/icon, sidebar sync, toolbar actions) by one low-priority tick
			// so they never stall ApplyFilesAndFoldersChangesAsync on the UI thread.
			DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
			{
				if (_inPlaceChromeSeq != seq || ShellViewModel is null)
					return;

				ToolbarViewModel.UpdateAdditionalActions();
				currentPage.ResetItemOpacity();

				var isTagSearch = args.NavPathParam is not null && args.NavPathParam.StartsWith("tag:");
				TabBarItemParameter = new()
				{
					InitialPageType = typeof(ModernShellPage),
					NavigationParameter = args.IsSearchResultPage && !isTagSearch ? args.SearchPathParam : args.NavPathParam
				};
			});
		}

		private void NavigateFrameOrInPlace(Type? sourcePageType, NavigationArguments args)
		{
			if (sourcePageType is not null &&
				IsInPlaceLayoutType(sourcePageType) &&
				ItemDisplayFrame.Content is BaseLayoutPage currentPage &&
				currentPage.GetType() == sourcePageType &&
				!args.IsLayoutSwitch &&
				!args.IsSearchResultPage &&
				!(_currentNavArgs?.IsSearchResultPage ?? false) &&
				_currentNavArgs is not null)
			{
				ItemDisplayFrame.BackStack.Add(new PageStackEntry(sourcePageType, _currentNavArgs, new SuppressNavigationTransitionInfo()));
				ItemDisplayFrame.ForwardStack.Clear();
				ExecuteInPlaceNavigation(currentPage, args);
				return;
			}

			var prevNavArgs = _currentNavArgs;
			var prevPageType = ItemDisplayFrame.CurrentSourcePageType;
			var needsBackStackFix = _hasInPlaceNavSinceFrameNav && prevNavArgs is not null && prevPageType is not null;

			ItemDisplayFrame.Navigate(sourcePageType, args, new SuppressNavigationTransitionInfo());

			if (needsBackStackFix && ItemDisplayFrame.BackStack.Count > 0)
			{
				ItemDisplayFrame.BackStack[^1] = new PageStackEntry(prevPageType!, prevNavArgs, new SuppressNavigationTransitionInfo());
			}
		}

		protected override void ShellPage_NavigationRequested(object sender, PathNavigationEventArgs e)
		{
			NavigateFrameOrInPlace(
				InstanceViewModel.FolderSettings.GetLayoutType(e.ItemPath),
				new NavigationArguments()
				{
					NavPathParam = e.ItemPath,
					AssociatedTabInstance = this
				});
		}

		protected override void OnNavigationParamsChanged()
		{
			var navParams = NavParams;
			if (string.IsNullOrEmpty(navParams?.NavPath) || navParams.NavPath == "Home")
			{
				NavigateHome();
			}
			else if (navParams.NavPath == "ReleaseNotes")
			{
				NavigateToReleaseNotes();
			}
			else if (navParams.NavPath == "Settings")
			{
				NavigateToSettings(navParams.SelectItem);
			}
			else
			{
				var isTagSearch = navParams.NavPath.StartsWith("tag:");

				ItemDisplayFrame.Navigate(
					InstanceViewModel.FolderSettings.GetLayoutType(navParams.NavPath),
					new NavigationArguments()
					{
						NavPathParam = navParams.NavPath,
						SelectItems = !string.IsNullOrWhiteSpace(navParams.SelectItem) ? (string[])[navParams.SelectItem] : null,
						IsSearchResultPage = isTagSearch,
						SearchPathParam = isTagSearch ? "Home" : null,
						SearchQuery = isTagSearch ? navParams.NavPath : null,
						AssociatedTabInstance = this
					});
			}
		}

		protected override async void ViewModel_WorkingDirectoryModified(object? sender, WorkingDirectoryModifiedEventArgs e)
		{
			if (e is null || string.IsNullOrWhiteSpace(e.Path))
				return;

			if (e.IsLibrary)
				await UpdatePathUIToWorkingDirectoryAsync(null, e.Name);
			else
				await UpdatePathUIToWorkingDirectoryAsync(e.Path);
		}

		private async void ItemDisplayFrame_Navigated(object sender, NavigationEventArgs e)
		{
			_currentNavArgs = e.Parameter as NavigationArguments;
			_hasInPlaceNavSinceFrameNav = false;

			ContentPage = await GetContentOrNullAsync();

			ToolbarViewModel.UpdateAdditionalActions();
			if (ItemDisplayFrame.CurrentSourcePageType == typeof(DetailsLayoutPage) ||
				ItemDisplayFrame.CurrentSourcePageType == typeof(GridLayoutPage))
			{
				// Reset DataGrid Rows that may be in "cut" command mode
				ContentPage?.ResetItemOpacity();
			}

			var parameters = (e.Parameter as NavigationArguments)!;
			var isTagSearch = parameters.NavPathParam is not null && parameters.NavPathParam.StartsWith("tag:");
			TabBarItemParameter = new()
			{
				InitialPageType = typeof(ModernShellPage),
				NavigationParameter = parameters.IsSearchResultPage && !isTagSearch ? parameters.SearchPathParam : parameters.NavPathParam
			};

			if (parameters.IsLayoutSwitch)
				FilesystemViewModel_DirectoryInfoUpdated(sender, EventArgs.Empty);

			// Update the ShellViewModel with the current working directory
			// Fixes https://github.com/files-community/Files/issues/17469
			if (parameters.IsSearchResultPage == false)
				ShellViewModel!.IsSearchResults = false;

			_navigationInteractionTracker.CanNavigateBackward = CanNavigateBackward;
			_navigationInteractionTracker.CanNavigateForward = CanNavigateForward;
		}

		private void OverscrollNavigationRequested(object? sender, OverscrollNavigationEventArgs e)
		{
			switch (e)
			{
				case OverscrollNavigationEventArgs.Forward:
					Forward_Click();
					break;

				case OverscrollNavigationEventArgs.Back:
					Back_Click();
					break;
			}
		}

		public override void Back_Click()
		{
			ToolbarViewModel.CanGoBack = false;
			if (!ItemDisplayFrame.CanGoBack)
				return;

			var previousEntry = ItemDisplayFrame.BackStack[^1];
			if (ItemDisplayFrame.Content is BaseLayoutPage currentPage &&
				IsInPlaceLayoutType(currentPage.GetType()) &&
				previousEntry.SourcePageType == currentPage.GetType() &&
				previousEntry.Parameter is NavigationArguments prevArgs &&
				!prevArgs.IsSearchResultPage &&
				!(_currentNavArgs?.IsSearchResultPage ?? false) &&
				_currentNavArgs is not null)
			{
				HandleBackForwardRequest(previousEntry);
				ItemDisplayFrame.BackStack.RemoveAt(ItemDisplayFrame.BackStack.Count - 1);
				ItemDisplayFrame.ForwardStack.Add(new PageStackEntry(currentPage.GetType(), _currentNavArgs, new SuppressNavigationTransitionInfo()));
				ExecuteInPlaceNavigation(currentPage, prevArgs);
				return;
			}

			var curNavArgs = _currentNavArgs;
			var curPageType = ItemDisplayFrame.CurrentSourcePageType;
			var needsForwardFix = _hasInPlaceNavSinceFrameNav && curNavArgs is not null && curPageType is not null;

			base.Back_Click();

			if (needsForwardFix && ItemDisplayFrame.ForwardStack.Count > 0)
				ItemDisplayFrame.ForwardStack[^1] = new PageStackEntry(curPageType!, curNavArgs, new SuppressNavigationTransitionInfo());
		}

		public override void Forward_Click()
		{
			ToolbarViewModel.CanGoForward = false;
			if (!ItemDisplayFrame.CanGoForward)
				return;

			var forwardEntry = ItemDisplayFrame.ForwardStack[^1];
			if (ItemDisplayFrame.Content is BaseLayoutPage currentPage &&
				IsInPlaceLayoutType(currentPage.GetType()) &&
				forwardEntry.SourcePageType == currentPage.GetType() &&
				forwardEntry.Parameter is NavigationArguments nextArgs &&
				!nextArgs.IsSearchResultPage &&
				!(_currentNavArgs?.IsSearchResultPage ?? false) &&
				_currentNavArgs is not null)
			{
				HandleBackForwardRequest(forwardEntry);
				ItemDisplayFrame.ForwardStack.RemoveAt(ItemDisplayFrame.ForwardStack.Count - 1);
				ItemDisplayFrame.BackStack.Add(new PageStackEntry(currentPage.GetType(), _currentNavArgs, new SuppressNavigationTransitionInfo()));
				ExecuteInPlaceNavigation(currentPage, nextArgs);
				return;
			}

			var curNavArgs = _currentNavArgs;
			var curPageType = ItemDisplayFrame.CurrentSourcePageType;
			var needsBackFix = _hasInPlaceNavSinceFrameNav && curNavArgs is not null && curPageType is not null;

			base.Forward_Click();

			if (needsBackFix && ItemDisplayFrame.BackStack.Count > 0)
				ItemDisplayFrame.BackStack[^1] = new PageStackEntry(curPageType!, curNavArgs, new SuppressNavigationTransitionInfo());
		}

		public override void Up_Click()
		{
			if (!ToolbarViewModel.CanNavigateToParent)
				return;

			ToolbarViewModel.CanNavigateToParent = false;
			if (string.IsNullOrEmpty(ShellViewModel?.WorkingDirectory))
				return;

			bool isPathRooted = string.Equals(ShellViewModel.WorkingDirectory, PathNormalization.GetPathRoot(ShellViewModel.WorkingDirectory), StringComparison.OrdinalIgnoreCase);
			if (isPathRooted)
			{
				NavigateHome();
			}
			else
			{
				string parentDirectoryOfPath = ShellViewModel.WorkingDirectory.TrimEnd('\\', '/');

				var lastSlashIndex = parentDirectoryOfPath.LastIndexOf('\\');
				if (lastSlashIndex == -1)
					lastSlashIndex = parentDirectoryOfPath.LastIndexOf('/');
				if (lastSlashIndex != -1)
					parentDirectoryOfPath = ShellViewModel.WorkingDirectory.Remove(lastSlashIndex);
				if (parentDirectoryOfPath.EndsWith(':'))
					parentDirectoryOfPath += '\\';

				SelectSidebarItemFromPath();
				NavigateFrameOrInPlace(
					InstanceViewModel.FolderSettings.GetLayoutType(parentDirectoryOfPath),
					new NavigationArguments()
					{
						NavPathParam = parentDirectoryOfPath,
						AssociatedTabInstance = this
					});
			}
		}

		public override void Dispose()
		{
			Bindings.StopTracking();
			ContentChanged -= ModernShellPage_ContentChanged;
			ToolbarViewModel.RefreshWidgetsRequested -= ModernShellPage_RefreshWidgetsRequested;
			if (ShellViewModel is not null)
				ShellViewModel.FocusFilterHeader -= ShellViewModel_FocusFilterHeader;
			ItemDisplayFrame.Navigated -= ItemDisplayFrame_Navigated;
			_navigationInteractionTracker.NavigationRequested -= OverscrollNavigationRequested;
			_navigationInteractionTracker.Dispose();

			base.Dispose();
		}

		public override void NavigateHome()
		{
			NavigateFrameOrInPlace(
				typeof(HomePage),
				new NavigationArguments()
				{
					NavPathParam = "Home",
					AssociatedTabInstance = this
				});
		}

		public override void NavigateToReleaseNotes()
		{
			NavigateFrameOrInPlace(
				typeof(ReleaseNotesPage),
				new NavigationArguments()
				{
					NavPathParam = "ReleaseNotes",
					AssociatedTabInstance = this
				});
		}

		public override void NavigateToSettings(string? selectItem = null)
		{
			NavigateFrameOrInPlace(
				typeof(SettingsPage),
				new NavigationArguments()
				{
					NavPathParam = "Settings",
					SelectItems = !string.IsNullOrWhiteSpace(selectItem) ? new[] { selectItem } : null,
					AssociatedTabInstance = this
				});
		}

		public override void NavigateToPath(string? navigationPath, Type? sourcePageType, NavigationArguments? navArgs = null)
		{
			var shellViewModel = ShellViewModel!;
			shellViewModel.FilesAndFoldersFilter = null;

			if (sourcePageType is null && !string.IsNullOrEmpty(navigationPath))
				sourcePageType = InstanceViewModel.FolderSettings.GetLayoutType(navigationPath);

			if (navArgs is not null && navArgs.AssociatedTabInstance is not null)
			{
				NavigateFrameOrInPlace(sourcePageType, navArgs);
			}
			else
			{
				if ((string.IsNullOrEmpty(navigationPath) ||
					string.IsNullOrEmpty(shellViewModel.WorkingDirectory) ||
					navigationPath.TrimEnd(Path.DirectorySeparatorChar).Equals(
						shellViewModel.WorkingDirectory.TrimEnd(Path.DirectorySeparatorChar),
						StringComparison.OrdinalIgnoreCase)) &&
					(TabBarItemParameter?.NavigationParameter is not string navArg ||
					string.IsNullOrEmpty(navArg) ||
					!navArg.StartsWith("tag:"))) // Return if already selected
				{
					if (InstanceViewModel?.FolderSettings is LayoutPreferencesManager fsModel)
						fsModel.IsLayoutModeChanging = false;

					return;
				}

				if (string.IsNullOrEmpty(navigationPath))
					return;

				NavigateFrameOrInPlace(
					sourcePageType,
					new NavigationArguments()
					{
						NavPathParam = navigationPath,
						AssociatedTabInstance = this
					});
			}

			ToolbarViewModel.PathControlDisplayText = shellViewModel.WorkingDirectory;
		}

		private void FilterTextBox_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
		{
			if (e.Key is VirtualKey.Escape &&
				SlimContentPage is BaseGroupableLayoutPage { IsLoaded: true } svb)
				SlimContentPage.ItemManipulationModel.FocusFileList();
		}
	}
}
