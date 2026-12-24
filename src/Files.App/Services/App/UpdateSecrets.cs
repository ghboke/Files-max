// Copyright (c) Files Community
// Licensed under the MIT License.

namespace Files.App.Services
{
	/// <summary>
	/// Holds optional private update server configuration injected via gitignored <c>UpdateSecrets.local.cs</c>.
	/// Public open-source builds leave these empty and fall back to public GitHub Releases.
	/// </summary>
	internal static partial class UpdateSecrets
	{
		public static readonly string CheckUrl;
		public static readonly string ApiKey;
		public static readonly string ChangelogUrl;
		public static readonly string DownloadUrl;
		public static readonly string ProductKey;
		public static readonly string Channel;

		public static bool HasPrivateUpdateApi =>
			!string.IsNullOrWhiteSpace(CheckUrl) && !string.IsNullOrWhiteSpace(ApiKey);

		static UpdateSecrets()
		{
			var checkUrl = string.Empty;
			var apiKey = string.Empty;
			var changelogUrl = string.Empty;
			var downloadUrl = string.Empty;
			var productKey = "files_max";
			var channel = "stable";

			LoadPrivateConfig(ref checkUrl, ref apiKey, ref changelogUrl, ref downloadUrl, ref productKey, ref channel);

			CheckUrl = checkUrl;
			ApiKey = apiKey;
			ChangelogUrl = changelogUrl;
			DownloadUrl = downloadUrl;
			ProductKey = productKey;
			Channel = channel;
		}

		static partial void LoadPrivateConfig(
			ref string checkUrl,
			ref string apiKey,
			ref string changelogUrl,
			ref string downloadUrl,
			ref string productKey,
			ref string channel);
	}
}
