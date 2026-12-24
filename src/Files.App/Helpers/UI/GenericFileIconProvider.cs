// Copyright (c) Files Community
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System.IO;
using System.Text;
using Windows.Storage.Streams;

namespace Files.App.Helpers
{
	/// <summary>
	/// Provides cached Win11 Fluent-style colored SVG icons for 24 common file and folder categories.
	/// Used for instant, zero-SMB-I/O icon rendering on network shares and fast fallback placeholders.
	/// </summary>
	internal static class GenericFileIconProvider
	{
		private static readonly Dictionary<string, SvgImageSource> _svgCache = new(StringComparer.Ordinal);
		private static bool _warmedUp;

		private const int MaxCachedPathIcons = 1024;
		private static readonly object _pathIconGate = new();
		private static readonly Dictionary<PathIconKey, LinkedListNode<(PathIconKey Key, BitmapImage Image)>> _pathIconMap = new();
		private static readonly LinkedList<(PathIconKey Key, BitmapImage Image)> _pathIconLru = new();

		private readonly struct PathIconKey : IEquatable<PathIconKey>
		{
			public readonly string NormalizedPath;
			public readonly long ModifiedUtcTicks;
			public readonly uint IconSize;
			public readonly double Dpi;

			public PathIconKey(string normalizedPath, long modifiedUtcTicks, uint iconSize, double dpi)
			{
				NormalizedPath = normalizedPath;
				ModifiedUtcTicks = modifiedUtcTicks;
				IconSize = iconSize;
				Dpi = dpi;
			}

			public bool Equals(PathIconKey other)
				=> ModifiedUtcTicks == other.ModifiedUtcTicks
					&& IconSize == other.IconSize
					&& Dpi.Equals(other.Dpi)
					&& StringComparer.OrdinalIgnoreCase.Equals(NormalizedPath, other.NormalizedPath);

			public override bool Equals(object? obj) => obj is PathIconKey other && Equals(other);

			public override int GetHashCode()
				=> HashCode.Combine(
					StringComparer.OrdinalIgnoreCase.GetHashCode(NormalizedPath),
					ModifiedUtcTicks,
					IconSize,
					Dpi);
		}

		public static bool TryGetCachedPathIcon(ListedItem item, uint iconSize, out BitmapImage image)
		{
			image = null!;
			var path = item.ItemPath;
			if (string.IsNullOrEmpty(path))
				return false;

			var key = new PathIconKey(path.TrimEnd('\\', '/'), item.ItemDateModifiedReal.UtcTicks, iconSize, App.AppModel.AppWindowDPI);
			lock (_pathIconGate)
			{
				if (!_pathIconMap.TryGetValue(key, out var node))
					return false;

				_pathIconLru.Remove(node);
				_pathIconLru.AddFirst(node);
				image = node.Value.Image;
				return true;
			}
		}

		public static void SetCachedPathIcon(ListedItem item, uint iconSize, BitmapImage image)
		{
			var path = item.ItemPath;
			if (string.IsNullOrEmpty(path))
				return;

			var key = new PathIconKey(path.TrimEnd('\\', '/'), item.ItemDateModifiedReal.UtcTicks, iconSize, App.AppModel.AppWindowDPI);
			lock (_pathIconGate)
			{
				if (_pathIconMap.TryGetValue(key, out var existing))
				{
					_pathIconLru.Remove(existing);
					_pathIconMap.Remove(key);
				}

				var node = _pathIconLru.AddFirst((key, image));
				_pathIconMap[key] = node;

				while (_pathIconLru.Count > MaxCachedPathIcons && _pathIconLru.Last is { } oldest)
				{
					_pathIconMap.Remove(oldest.Value.Key);
					_pathIconLru.RemoveLast();
				}
			}
		}

		private static readonly HashSet<string> _perFileIconExtensions = new(StringComparer.OrdinalIgnoreCase)
		{
			".exe", ".msi", ".msix", ".appx", ".appxbundle", ".msixbundle", ".com", ".scr", ".cpl",
			".lnk", ".url", ".website",
			".ico", ".cur", ".ani",
		};

		private static readonly HashSet<string> _thumbnailCategories = new(StringComparer.Ordinal)
		{
			"image", "video", "design", "pdf",
		};

		private static readonly HashSet<string> _specialFolderPaths = BuildSpecialFolderPaths();

		private static HashSet<string> BuildSpecialFolderPaths()
		{
			var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			void AddPath(string? p)
			{
				if (!string.IsNullOrWhiteSpace(p))
					set.Add(p.TrimEnd('\\', '/'));
			}

			AddPath(Constants.UserEnvironmentPaths.DesktopPath);
			AddPath(Constants.UserEnvironmentPaths.DownloadsPath);
			AddPath(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
			AddPath(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
			AddPath(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic));
			AddPath(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));
			AddPath(Constants.UserEnvironmentPaths.RecycleBinPath);
			AddPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
			return set;
		}

		/// <summary>
		/// Returns true when the item should directly use our built-in Win11 Fluent SVG icon without
		/// calling Windows Shell COM (IShellItemImageFactory / SHGetFileInfo).
		/// Keeps real Shell icons for executables, shortcuts, .ico/.cur, special/custom folders (ReadOnly/System),
		/// and keeps real thumbnails for images/videos/PDFs/design files in large-icon views.
		/// </summary>
		public static bool ShouldUseGenericIconDirectly(ListedItem item, bool returnIconOnly)
		{
			if (item.IsShortcut)
				return false;

			if (item.IsFolder)
			{
				if (item.HasCustomFolderIconHint)
					return false;

				var path = item.ItemPath;
				if (!string.IsNullOrEmpty(path))
				{
					var trimmed = path.TrimEnd('\\', '/');
					// Keep real icons for drive roots (e.g. "C:") and known special user folders
					if (trimmed.Length <= 2 || _specialFolderPaths.Contains(trimmed))
						return false;
				}

				return true;
			}

			var ext = item.FileExtension;
			if (!string.IsNullOrEmpty(ext) && _perFileIconExtensions.Contains(ext))
				return false;

			if (!returnIconOnly && _thumbnailCategories.Contains(GetCategory(false, ext, false)))
				return false;

			return true;
		}

		private static readonly string[] _allCategories =
		[
			"folder", "shortcut", "exe", "script", "dll", "archive", "iso",
			"image", "design", "video", "audio", "pdf", "word", "sheet", "ppt",
			"markdown", "text", "config", "code", "web", "db", "font", "ebook", "file"
		];

		/// <summary>
		/// Pre-decodes all 24 SVG icons on the UI thread so every category renders with zero delay.
		/// </summary>
		public static void WarmupAllIcons()
		{
			if (_warmedUp)
				return;

			_warmedUp = true;
			foreach (var cat in _allCategories)
				GetOrCreateCategoryIcon(cat);
		}

		private static readonly Dictionary<string, string> _extensionToCategory = new(StringComparer.OrdinalIgnoreCase)
		{
			// Shortcuts
			[".lnk"] = "shortcut", [".url"] = "shortcut", [".website"] = "shortcut",

			// Executables & installers
			[".exe"] = "exe", [".msi"] = "exe", [".msix"] = "exe", [".appx"] = "exe", [".appxbundle"] = "exe", [".msixbundle"] = "exe", [".com"] = "exe", [".scr"] = "exe",

			// Scripts & terminal
			[".bat"] = "script", [".cmd"] = "script", [".ps1"] = "script", [".psm1"] = "script", [".sh"] = "script", [".bash"] = "script", [".zsh"] = "script", [".vbs"] = "script", [".ahk"] = "script",

			// Libraries & system binaries
			[".dll"] = "dll", [".sys"] = "dll", [".drv"] = "dll", [".ocx"] = "dll", [".cpl"] = "dll", [".so"] = "dll", [".lib"] = "dll", [".winmd"] = "dll", [".pdb"] = "dll",

			// Archives
			[".zip"] = "archive", [".7z"] = "archive", [".rar"] = "archive", [".tar"] = "archive", [".gz"] = "archive", [".tgz"] = "archive", [".bz2"] = "archive", [".xz"] = "archive", [".zst"] = "archive", [".cab"] = "archive", [".nupkg"] = "archive", [".jar"] = "archive",

			// Disk images
			[".iso"] = "iso", [".img"] = "iso", [".vhd"] = "iso", [".vhdx"] = "iso", [".vmdk"] = "iso", [".wim"] = "iso", [".esd"] = "iso", [".dmg"] = "iso",

			// Images
			[".png"] = "image", [".jpg"] = "image", [".jpeg"] = "image", [".webp"] = "image", [".gif"] = "image", [".bmp"] = "image", [".ico"] = "image", [".tif"] = "image", [".tiff"] = "image", [".heic"] = "image", [".avif"] = "image", [".jxl"] = "image", [".raw"] = "image",

			// Vector & design
			[".svg"] = "design", [".psd"] = "design", [".ai"] = "design", [".eps"] = "design", [".fig"] = "design", [".xd"] = "design", [".sketch"] = "design", [".blend"] = "design", [".cdr"] = "design",

			// Video
			[".mp4"] = "video", [".mkv"] = "video", [".avi"] = "video", [".mov"] = "video", [".wmv"] = "video", [".flv"] = "video", [".webm"] = "video", [".m4v"] = "video", [".ts"] = "video", [".mpg"] = "video", [".mpeg"] = "video",

			// Audio
			[".mp3"] = "audio", [".flac"] = "audio", [".wav"] = "audio", [".aac"] = "audio", [".ogg"] = "audio", [".m4a"] = "audio", [".wma"] = "audio", [".opus"] = "audio", [".ape"] = "audio", [".mid"] = "audio",

			// PDF
			[".pdf"] = "pdf",

			// Word documents
			[".doc"] = "word", [".docx"] = "word", [".docm"] = "word", [".rtf"] = "word", [".odt"] = "word", [".wps"] = "word",

			// Spreadsheets
			[".xls"] = "sheet", [".xlsx"] = "sheet", [".xlsm"] = "sheet", [".xlsb"] = "sheet", [".csv"] = "sheet", [".tsv"] = "sheet", [".ods"] = "sheet", [".et"] = "sheet",

			// Presentations
			[".ppt"] = "ppt", [".pptx"] = "ppt", [".pptm"] = "ppt", [".odp"] = "ppt", [".dps"] = "ppt",

			// Markdown
			[".md"] = "markdown", [".markdown"] = "markdown", [".mdx"] = "markdown",

			// Plain text & logs
			[".txt"] = "text", [".log"] = "text", [".nfo"] = "text", [".srt"] = "text", [".ass"] = "text", [".lrc"] = "text",

			// Configuration & data
			[".json"] = "config", [".jsonc"] = "config", [".yaml"] = "config", [".yml"] = "config", [".xml"] = "config", [".toml"] = "config", [".ini"] = "config", [".cfg"] = "config", [".conf"] = "config", [".env"] = "config", [".reg"] = "config", [".props"] = "config", [".targets"] = "config", [".csproj"] = "config", [".sln"] = "config", [".slnx"] = "config", [".manifest"] = "config",

			// Source code
			[".cs"] = "code", [".rs"] = "code", [".py"] = "code", [".js"] = "code", [".mjs"] = "code", [".cjs"] = "code", [".jsx"] = "code", [".tsx"] = "code", [".go"] = "code", [".java"] = "code", [".kt"] = "code", [".c"] = "code", [".h"] = "code", [".cpp"] = "code", [".hpp"] = "code", [".cc"] = "code", [".php"] = "code", [".rb"] = "code", [".swift"] = "code", [".lua"] = "code", [".dart"] = "code", [".vue"] = "code", [".svelte"] = "code", [".xaml"] = "code",

			// Web
			[".html"] = "web", [".htm"] = "web", [".css"] = "web", [".scss"] = "web", [".less"] = "web", [".mhtml"] = "web",

			// Databases
			[".db"] = "db", [".sqlite"] = "db", [".sqlite3"] = "db", [".sql"] = "db", [".mdb"] = "db", [".accdb"] = "db", [".dbf"] = "db",

			// Fonts
			[".ttf"] = "font", [".otf"] = "font", [".woff"] = "font", [".woff2"] = "font", [".fon"] = "font", [".ttc"] = "font",

			// Ebooks
			[".epub"] = "ebook", [".mobi"] = "ebook", [".azw3"] = "ebook", [".djvu"] = "ebook", [".fb2"] = "ebook", [".chm"] = "ebook",
		};

		public static string GetCategory(bool isFolder, string? extension, bool isShortcut)
		{
			if (isFolder)
				return "folder";

			if (isShortcut)
				return "shortcut";

			if (!string.IsNullOrEmpty(extension) && _extensionToCategory.TryGetValue(extension, out var category))
				return category;

			return "file";
		}

		/// <summary>
		/// Must be called on the UI thread. Returns a cached Win11 Fluent SVG <see cref="ImageSource"/>.
		/// </summary>
		public static ImageSource GetOrCreateIcon(bool isFolder, string? extension, bool isShortcut)
		{
			if (!_warmedUp)
				WarmupAllIcons();

			return GetOrCreateCategoryIcon(GetCategory(isFolder, extension, isShortcut));
		}

		private static ImageSource GetOrCreateCategoryIcon(string category)
		{
			if (_svgCache.TryGetValue(category, out var existing))
				return existing;

			var svg = new SvgImageSource
			{
				RasterizePixelWidth = 64,
				RasterizePixelHeight = 64,
			};
			_svgCache[category] = svg;

			var markup = GetSvgMarkup(category);
			_ = LoadSvgAsync(svg, markup);
			return svg;
		}

		private static async Task LoadSvgAsync(SvgImageSource target, string svgMarkup)
		{
			try
			{
				using var stream = new InMemoryRandomAccessStream();
				using (var writer = new DataWriter(stream))
				{
					writer.WriteBytes(Encoding.UTF8.GetBytes(svgMarkup));
					await writer.StoreAsync();
					await writer.FlushAsync();
					writer.DetachStream();
				}
				stream.Seek(0);
				var status = await target.SetSourceAsync(stream);
				if (status != SvgImageSourceLoadStatus.Success)
					App.Logger.LogWarning("GenericFileIconProvider failed to load SVG icon: {Status}", status);
			}
			catch (Exception ex)
			{
				App.Logger.LogWarning(ex, "GenericFileIconProvider failed to decode SVG icon.");
			}
		}

		private static string DocWrap(string uid, string c1, string c2, string inner) =>
			$"""
			<svg width="32" height="32" viewBox="0 0 32 32" xmlns="http://www.w3.org/2000/svg">
			  <defs>
			    <linearGradient id="p{uid}" x1="0" y1="0" x2="0" y2="1">
			      <stop offset="0%" stop-color="#FFFFFF"/><stop offset="100%" stop-color="#E7EEF6"/>
			    </linearGradient>
			    <linearGradient id="a{uid}" x1="0" y1="0" x2="1" y2="1">
			      <stop offset="0%" stop-color="{c1}"/><stop offset="100%" stop-color="{c2}"/>
			    </linearGradient>
			  </defs>
			  <path d="M7 3.5A2.5 2.5 0 0 1 9.5 1H19l7 7v20.5a2.5 2.5 0 0 1-2.5 2.5h-14A2.5 2.5 0 0 1 7 28.5v-25Z" fill="url(#p{uid})" stroke="#C4CFDC" stroke-width="1"/>
			  <path d="M19 1v5.5A1.5 1.5 0 0 0 20.5 8H26l-7-7Z" fill="#D4DFEC"/>
			  {inner}
			</svg>
			""";

		private static string GetSvgMarkup(string category) => category switch
		{
			"folder" => """
				<svg width="32" height="32" viewBox="0 0 32 32" xmlns="http://www.w3.org/2000/svg">
				  <defs>
				    <linearGradient id="w11fb" x1="0" y1="0" x2="0" y2="1"><stop offset="0%" stop-color="#FFD86B"/><stop offset="100%" stop-color="#E59800"/></linearGradient>
				    <linearGradient id="w11ff" x1="0" y1="0" x2="0" y2="1"><stop offset="0%" stop-color="#FFE794"/><stop offset="55%" stop-color="#FFCA3A"/><stop offset="100%" stop-color="#F2A900"/></linearGradient>
				  </defs>
				  <path d="M2.5 7.5A2.5 2.5 0 0 1 5 5h6.4c.7 0 1.37.28 1.86.78L15 7.5h12A2.5 2.5 0 0 1 29.5 10v15.5A2.5 2.5 0 0 1 27 28H5a2.5 2.5 0 0 1-2.5-2.5v-18Z" fill="url(#w11fb)"/>
				  <path d="M2.5 11.5A2 2 0 0 1 4.5 9.5h8.2c.6 0 1.18-.24 1.6-.66l.9-.9c.42-.42 1-.66 1.6-.66H27.5A2 2 0 0 1 29.5 9.28V25.5A2.5 2.5 0 0 1 27 28H5a2.5 2.5 0 0 1-2.5-2.5v-14Z" fill="url(#w11ff)"/>
				  <path d="M4.5 10.2h8.2c.75 0 1.48-.3 2.01-.83l.85-.85c.33-.33.77-.52 1.24-.52H27.5" fill="none" stroke="#FFFFFF" stroke-opacity="0.55" stroke-width="1"/>
				</svg>
				""",

			"shortcut" => DocWrap("lnk", "#38BDF8", "#0284C7", """
				<rect x="10.5" y="11" width="11.5" height="2" rx="1" fill="#CBD5E1"/>
				<rect x="10.5" y="15" width="8.5" height="2" rx="1" fill="#CBD5E1"/>
				<rect x="3" y="17.5" width="12" height="12" rx="3" fill="url(#alnk)" stroke="#FFFFFF" stroke-width="1.2"/>
				<path d="M6.5 25.5c.3-2.6 1.8-4 4.5-4h1M10 19.5l2.2 2-2.2 2" fill="none" stroke="#FFFFFF" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"/>
				"""),

			"exe" => """
				<svg width="32" height="32" viewBox="0 0 32 32" xmlns="http://www.w3.org/2000/svg">
				  <defs>
				    <linearGradient id="w11ex1" x1="0" y1="0" x2="1" y2="1"><stop offset="0%" stop-color="#4CC2FF"/><stop offset="100%" stop-color="#0067C0"/></linearGradient>
				    <linearGradient id="w11ex2" x1="0" y1="0" x2="0" y2="1"><stop offset="0%" stop-color="#FFFFFF"/><stop offset="100%" stop-color="#E5EDF5"/></linearGradient>
				  </defs>
				  <rect x="2.5" y="4.5" width="27" height="23" rx="3.5" fill="url(#w11ex2)" stroke="#B8C7D9" stroke-width="1"/>
				  <path d="M2.5 8A3.5 3.5 0 0 1 6 4.5h20A3.5 3.5 0 0 1 29.5 8v3h-27V8Z" fill="url(#w11ex1)"/>
				  <circle cx="6.5" cy="7.8" r="1.1" fill="#FFFFFF" fill-opacity="0.9"/>
				  <circle cx="10" cy="7.8" r="1.1" fill="#FFFFFF" fill-opacity="0.65"/>
				  <rect x="6.5" y="14.5" width="8.5" height="9" rx="1.8" fill="url(#w11ex1)"/>
				  <rect x="17" y="14.5" width="8.5" height="3.8" rx="1.2" fill="#8AB4F8"/>
				  <rect x="17" y="20" width="6" height="3.5" rx="1.2" fill="#BFD7FA"/>
				</svg>
				""",

			"script" => """
				<svg width="32" height="32" viewBox="0 0 32 32" xmlns="http://www.w3.org/2000/svg">
				  <defs><linearGradient id="w11sc" x1="0" y1="0" x2="1" y2="1"><stop offset="0%" stop-color="#334155"/><stop offset="100%" stop-color="#0F172A"/></linearGradient></defs>
				  <rect x="2.5" y="4.5" width="27" height="23" rx="3.5" fill="url(#w11sc)" stroke="#475569" stroke-width="1"/>
				  <path d="M2.5 8A3.5 3.5 0 0 1 6 4.5h20A3.5 3.5 0 0 1 29.5 8v2.5h-27V8Z" fill="#475569"/>
				  <path d="M7.5 14.5l4.5 3.5-4.5 3.5" fill="none" stroke="#38BDF8" stroke-width="2.1" stroke-linecap="round" stroke-linejoin="round"/>
				  <rect x="14.5" y="20" width="9" height="2" rx="1" fill="#4ADE80"/>
				</svg>
				""",

			"dll" => DocWrap("dll", "#64748B", "#334155", """
				<circle cx="16.5" cy="18.5" r="5.2" fill="none" stroke="url(#adll)" stroke-width="2.4" stroke-dasharray="2.4 1.6"/>
				<circle cx="16.5" cy="18.5" r="2.2" fill="#64748B"/>
				"""),

			"archive" => """
				<svg width="32" height="32" viewBox="0 0 32 32" xmlns="http://www.w3.org/2000/svg">
				  <defs><linearGradient id="w11ar" x1="0" y1="0" x2="0" y2="1"><stop offset="0%" stop-color="#FFE082"/><stop offset="100%" stop-color="#E09100"/></linearGradient></defs>
				  <path d="M3 7.5A2.5 2.5 0 0 1 5.5 5h6.2c.7 0 1.37.28 1.86.78L15.3 7.5H26.5A2.5 2.5 0 0 1 29 10v15.5A2.5 2.5 0 0 1 26.5 28h-21A2.5 2.5 0 0 1 3 25.5v-18Z" fill="url(#w11ar)"/>
				  <rect x="13.5" y="7.5" width="5" height="20.5" fill="#7A4F01" fill-opacity="0.28"/>
				  <rect x="14" y="9" width="2.2" height="2" rx="0.5" fill="#FFFFFF"/>
				  <rect x="15.8" y="11.5" width="2.2" height="2" rx="0.5" fill="#FFFFFF"/>
				  <rect x="14" y="14" width="2.2" height="2" rx="0.5" fill="#FFFFFF"/>
				  <rect x="15.8" y="16.5" width="2.2" height="2" rx="0.5" fill="#FFFFFF"/>
				  <rect x="13" y="19.5" width="6" height="5.5" rx="1.5" fill="#5C3B00"/>
				  <rect x="14.8" y="21" width="2.4" height="2.4" rx="0.6" fill="#FFE082"/>
				</svg>
				""",

			"iso" => """
				<svg width="32" height="32" viewBox="0 0 32 32" xmlns="http://www.w3.org/2000/svg">
				  <defs>
				    <linearGradient id="w11iso" x1="0" y1="0" x2="1" y2="1">
				      <stop offset="0%" stop-color="#E0F2FE"/><stop offset="45%" stop-color="#93C5FD"/><stop offset="75%" stop-color="#C4B5FD"/><stop offset="100%" stop-color="#E2E8F0"/>
				    </linearGradient>
				  </defs>
				  <circle cx="16" cy="16" r="13" fill="url(#w11iso)" stroke="#94A3B8" stroke-width="1"/>
				  <path d="M16 3A13 13 0 0 1 27.5 10L16 16Z" fill="#FFFFFF" fill-opacity="0.45"/>
				  <path d="M16 29A13 13 0 0 1 4.5 22L16 16Z" fill="#FFFFFF" fill-opacity="0.35"/>
				  <circle cx="16" cy="16" r="4.5" fill="#E2E8F0" stroke="#94A3B8" stroke-width="1"/>
				  <circle cx="16" cy="16" r="2" fill="#FFFFFF"/>
				</svg>
				""",

			"image" => DocWrap("img", "#38BDF8", "#0284C7", """
				<rect x="9.5" y="11.5" width="14" height="14" rx="2.2" fill="url(#aimg)"/>
				<circle cx="13.8" cy="15.5" r="1.7" fill="#FEF08A"/>
				<path d="M10.5 24l4-4.8 2.6 2.7 2.2-2.4 3.2 4.5H10.5Z" fill="#E0F2FE"/>
				"""),

			"design" => DocWrap("des", "#EC4899", "#8B5CF6", """
				<circle cx="14" cy="16.5" r="4" fill="#F472B6" fill-opacity="0.85"/>
				<rect x="15" y="16" width="7.5" height="7.5" rx="1.6" fill="url(#ades)" fill-opacity="0.9"/>
				<circle cx="14" cy="16.5" r="1.5" fill="#FFFFFF"/>
				"""),

			"video" => DocWrap("vid", "#A855F7", "#6D28D9", """
				<rect x="9.5" y="11.5" width="14" height="14" rx="2.5" fill="url(#avid)"/>
				<path d="M14.7 15.2l5.2 3.3-5.2 3.3v-6.6Z" fill="#FFFFFF"/>
				"""),

			"audio" => DocWrap("aud", "#F43F5E", "#BE123C", """
				<circle cx="16.5" cy="18.5" r="7" fill="url(#aaud)"/>
				<path d="M15 21.3a1.7 1.7 0 1 1-1.7-1.7c.3 0 .6.08.85.22V15l5-1.1v5.9a1.7 1.7 0 1 1-1.7-1.7c.3 0 .6.08.85.22v-2.7l-3.3.7v5Z" fill="#FFFFFF"/>
				"""),

			// Pure vector badges (Direct2D SvgImageSource does not render <text>)
			"pdf" => DocWrap("pdf", "#EF4444", "#B91C1C", """
				<rect x="3.5" y="13.5" width="15" height="10.5" rx="2.2" fill="url(#apdf)"/>
				<path d="M7.5 21.5c1.6-2.8 3-6.2 3.3-6.2.3 0 .4 3.4 2.8 4.9 1.3.8-4.7 1.7-6.1 1.3Z" fill="none" stroke="#FFFFFF" stroke-width="1.4" stroke-linejoin="round"/>
				<rect x="20" y="15" width="4" height="1.5" rx="0.75" fill="#FCA5A5"/>
				<rect x="20" y="18.2" width="4" height="1.5" rx="0.75" fill="#FCA5A5"/>
				<rect x="20" y="21.4" width="3" height="1.5" rx="0.75" fill="#FCA5A5"/>
				"""),

			"word" => DocWrap("doc", "#2B7CD3", "#185ABD", """
				<rect x="3.5" y="13.5" width="15" height="10.5" rx="2.2" fill="url(#adoc)"/>
				<path d="M6.8 16l1.4 5.5 1.6-4.2 1.6 4.2 1.4-5.5" fill="none" stroke="#FFFFFF" stroke-width="1.45" stroke-linecap="round" stroke-linejoin="round"/>
				<rect x="20" y="15" width="4" height="1.5" rx="0.75" fill="#93C5FD"/>
				<rect x="20" y="18.2" width="4" height="1.5" rx="0.75" fill="#93C5FD"/>
				<rect x="20" y="21.4" width="3" height="1.5" rx="0.75" fill="#93C5FD"/>
				"""),

			"sheet" => DocWrap("xls", "#22C55E", "#15803D", """
				<rect x="3.5" y="13.5" width="15" height="10.5" rx="2.2" fill="url(#axls)"/>
				<path d="M7 16.5h8M7 19h8M7 21.5h8M11 16.5v5" stroke="#FFFFFF" stroke-width="1.25" stroke-linecap="round"/>
				<rect x="20" y="15" width="4" height="1.5" rx="0.75" fill="#86EFAC"/>
				<rect x="20" y="18.2" width="4" height="1.5" rx="0.75" fill="#86EFAC"/>
				<rect x="20" y="21.4" width="3" height="1.5" rx="0.75" fill="#86EFAC"/>
				"""),

			"ppt" => DocWrap("ppt", "#F97316", "#C2410C", """
				<rect x="3.5" y="13.5" width="15" height="10.5" rx="2.2" fill="url(#appt)"/>
				<circle cx="11" cy="18.8" r="3.4" fill="none" stroke="#FFFFFF" stroke-width="1.4"/>
				<path d="M11 15.4v3.4h3.4" fill="none" stroke="#FFFFFF" stroke-width="1.4" stroke-linejoin="round"/>
				<rect x="20" y="15" width="4" height="1.5" rx="0.75" fill="#FDBA74"/>
				<rect x="20" y="18.2" width="4" height="1.5" rx="0.75" fill="#FDBA74"/>
				<rect x="20" y="21.4" width="3" height="1.5" rx="0.75" fill="#FDBA74"/>
				"""),

			"markdown" => DocWrap("md", "#334155", "#0F172A", """
				<rect x="9.5" y="13" width="14" height="11" rx="2" fill="url(#amd)"/>
				<path d="M11.8 21v-5h1.5l1.5 2 1.5-2h1.5v5h-1.4v-2.8l-1.6 2-1.6-2V21h-1.4Zm8.5-5v2.8h1.3l-2 2.2-2-2.2h1.3V16h1.4Z" fill="#FFFFFF"/>
				"""),

			"text" => DocWrap("txt", "#64748B", "#475569", """
				<rect x="10.5" y="12" width="12" height="2" rx="1" fill="#64748B"/>
				<rect x="10.5" y="16" width="12" height="2" rx="1" fill="#94A3B8"/>
				<rect x="10.5" y="20" width="9" height="2" rx="1" fill="#94A3B8"/>
				<rect x="10.5" y="24" width="6.5" height="2" rx="1" fill="#CBD5E1"/>
				"""),

			"config" => DocWrap("cfg", "#F59E0B", "#D97706", """
				<path d="M13.5 13c-1.5 0-2 .8-2 2v1.8c0 .8-.5 1.4-1.3 1.7.8.3 1.3.9 1.3 1.7V22c0 1.2.5 2 2 2" fill="none" stroke="#D97706" stroke-width="1.9" stroke-linecap="round"/>
				<path d="M19.5 13c1.5 0 2 .8 2 2v1.8c0 .8.5 1.4 1.3 1.7-.8.3-1.3.9-1.3 1.7V22c0 1.2-.5 2-2 2" fill="none" stroke="#D97706" stroke-width="1.9" stroke-linecap="round"/>
				<circle cx="16.5" cy="18.5" r="1.5" fill="#F59E0B"/>
				"""),

			"code" => DocWrap("cod", "#0EA5E9", "#2563EB", """
				<rect x="9.5" y="12.5" width="14" height="12.5" rx="2.2" fill="#1E293B"/>
				<path d="M14.5 16l-2.8 2.8 2.8 2.8M18.5 16l2.8 2.8-2.8 2.8" fill="none" stroke="#38BDF8" stroke-width="1.7" stroke-linecap="round" stroke-linejoin="round"/>
				"""),

			"web" => DocWrap("web", "#06B6D4", "#0284C7", """
				<circle cx="16.5" cy="18.5" r="6.2" fill="none" stroke="url(#aweb)" stroke-width="1.6"/>
				<ellipse cx="16.5" cy="18.5" rx="2.8" ry="6.2" fill="none" stroke="url(#aweb)" stroke-width="1.3"/>
				<path d="M10.6 18.5h11.8M11.6 15.3h9.8M11.6 21.7h9.8" stroke="url(#aweb)" stroke-width="1.2"/>
				"""),

			"db" => DocWrap("db", "#F59E0B", "#B45309", """
				<ellipse cx="16.5" cy="14" rx="6" ry="2.3" fill="#FBBF24"/>
				<path d="M10.5 14v9.5c0 1.27 2.69 2.3 6 2.3s6-1.03 6-2.3V14" fill="url(#adb)"/>
				<ellipse cx="16.5" cy="14" rx="6" ry="2.3" fill="#FDE68A"/>
				<path d="M10.5 18.8c0 1.27 2.69 2.3 6 2.3s6-1.03 6-2.3" fill="none" stroke="#FEF3C7" stroke-width="1.1"/>
				"""),

			"font" => DocWrap("fnt", "#8B5CF6", "#5B21B6", """
				<path d="M12.2 23l3.6-10h1.4l3.6 10M13.6 19.6h5.8" fill="none" stroke="url(#afnt)" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"/>
				"""),

			"ebook" => """
				<svg width="32" height="32" viewBox="0 0 32 32" xmlns="http://www.w3.org/2000/svg">
				  <defs><linearGradient id="w11eb" x1="0" y1="0" x2="1" y2="1"><stop offset="0%" stop-color="#34D399"/><stop offset="100%" stop-color="#047857"/></linearGradient></defs>
				  <rect x="6" y="3" width="20" height="26" rx="3" fill="url(#w11eb)"/>
				  <rect x="6" y="3" width="4.5" height="26" rx="1.5" fill="#065F46"/>
				  <rect x="13" y="8" width="9.5" height="2.2" rx="1" fill="#D1FAE5"/>
				  <rect x="13" y="12.2" width="7" height="1.8" rx="0.9" fill="#A7F3D0"/>
				  <path d="M20 3v7l-2-1.5L16 10V3Z" fill="#FEF08A"/>
				</svg>
				""",

			_ => DocWrap("gen", "#94A3B8", "#64748B", """
				<rect x="10.5" y="15" width="11" height="2" rx="1" fill="#CBD5E1"/>
				<rect x="10.5" y="19.5" width="8" height="2" rx="1" fill="#CBD5E1"/>
				"""),
		};
	}
}
