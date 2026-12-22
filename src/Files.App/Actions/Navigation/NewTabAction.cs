// Copyright (c) Files Community
// Licensed under the MIT License.

namespace Files.App.Actions
{
	[GeneratedRichCommand]
	internal sealed class NewTabAction : IAction
	{
		public string Label
			=> Strings.NewTab.GetLocalizedResource();

		public string Description
			=> Strings.NewTabDescription.GetLocalizedResource();

		public ActionCategory Category
			=> ActionCategory.Navigation;

		public HotKey HotKey
			=> new(Keys.T, KeyModifiers.Ctrl);

		public NewTabAction()
		{
		}

		public Task ExecuteAsync(object? parameter = null)
		{
			var contentPageContext = Ioc.Default.GetRequiredService<IContentPageContext>();
			if (contentPageContext.ShellPage?.PaneHolder is IShellPanesPage paneHolder)
			{
				paneHolder.OpenNewTabInActivePane();
				return Task.CompletedTask;
			}

			return NavigationHelpers.AddNewTabAsync();
		}
	}
}
