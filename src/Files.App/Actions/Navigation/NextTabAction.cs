// Copyright (c) Files Community
// Licensed under the MIT License.

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Files.App.Actions
{
	[GeneratedRichCommand]
	internal sealed partial class NextTabAction : ObservableObject, IAction
	{
		private readonly IMultitaskingContext multitaskingContext;
		private readonly IContentPageContext contentPageContext = Ioc.Default.GetRequiredService<IContentPageContext>();

		public string Label
			=> Strings.NextTab.GetLocalizedResource();

		public string Description
			=> Strings.NextTabDescription.GetLocalizedResource();

		public ActionCategory Category
			=> ActionCategory.Navigation;

		public bool IsExecutable
			=> true;

		public HotKey HotKey
			=> new(Keys.Tab, KeyModifiers.Ctrl);

		public NextTabAction()
		{
			multitaskingContext = Ioc.Default.GetRequiredService<IMultitaskingContext>();

			multitaskingContext.PropertyChanged += MultitaskingContext_PropertyChanged;
		}

		public Task ExecuteAsync(object? parameter = null)
		{
			if (contentPageContext.ShellPage?.PaneHolder is IShellPanesPage paneHolder)
			{
				paneHolder.SelectNextTabInActivePane();
				paneHolder.FocusActivePane();
			}

			return Task.CompletedTask;
		}

		private void MultitaskingContext_PropertyChanged(object? sender, PropertyChangedEventArgs e)
		{
			if (e.PropertyName == nameof(IMultitaskingContext.TabCount))
				OnPropertyChanged(nameof(IsExecutable));
		}
	}
}
