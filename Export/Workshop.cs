using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Rbx2Source.Export
{
    // Uploads an exported Garry's Mod addon to the Steam Workshop with the game's own tools: gmad packs the folder into a
    // .gma and gmpublish uploads it with a 512x512 JPEG icon. Steam must be running, signed in to an account that owns
    // Garry's Mod.
    public static class Workshop
    {
        // Kept in the addon folder but left out of the .gma (addon.json ignores it).
        public const string IconFile = "workshop_icon.jpg";

        // Where earlier versions kept the Workshop item from an upload (now in addon.json); still read for those addons.
        public const string IdFile = "src/workshop_id.txt";

        internal const int IconSize = 512;

        // The change note of a Workshop update: "Updated with RoPorter v2.1.3".
        internal static string ChangeNote => "Updated with RoPorter v" + typeof(Workshop).Assembly.GetName().Version.ToString(3);

        // The icon: the avatar's headshot (with the background the API gives it) filling the icon, or the item's thumbnail
        // centred. Anything transparent shows a light grey gradient behind it, which is also the icon without a thumbnail.
        public static void WriteIcon(byte[] thumbnail, string path, bool headshot = false)
        {
            using (var icon = new Picture(IconSize, IconSize))
            {
                icon.FillVertical(LightGrey, DarkGrey);
                if (thumbnail != null)
                    using (Picture image = Picture.Load(thumbnail))
                    {
                        // Headshots fill the icon; item thumbnails fill most of it. Both keep their proportions.
                        double fit = IconSize * (headshot ? 1 : 0.875) / Math.Max(image.Width, image.Height);
                        int width = (int)Math.Round(image.Width * fit), height = (int)Math.Round(image.Height * fit);
                        icon.Draw(image, (IconSize - width) / 2, (IconSize - height) / 2, width, height);
                    }
                icon.Save(path, PictureFormat.Jpeg, 92);
            }
        }

        // The icon's backdrop: a light grey gradient (ARGB).
        private const int LightGrey = unchecked((int)0xFFECEDEF), DarkGrey = unchecked((int)0xFFC4C7CC);

        // The Workshop page image (637x358, the size the Workshop shows it at): the user's profile background, or its colour,
        // or the icon's grey gradient, with the avatar's full-body render in the centre. gmpublish cannot upload it, so it is
        // left beside the addon to add on the Workshop page.
        public const string PreviewFile = "workshop_preview.jpg";
        private const int PreviewWidth = 637, PreviewHeight = 358;

        // color is the profile's background colour (ARGB), when it has one.
        public static void WritePreview(byte[] background, int? color, byte[] avatar, string path)
        {
            using (var preview = new Picture(PreviewWidth, PreviewHeight))
            {
                if (color.HasValue)
                    preview.Clear(color.Value | unchecked((int)0xFF000000));
                else
                    preview.FillVertical(LightGrey, DarkGrey);
                if (background != null)
                    using (Picture image = Picture.Load(background))
                    {
                        // Cover: scaled to fill the frame, cropped evenly on the long side.
                        double fit = Math.Max((double)PreviewWidth / image.Width, (double)PreviewHeight / image.Height);
                        int width = (int)Math.Ceiling(image.Width * fit), height = (int)Math.Ceiling(image.Height * fit);
                        preview.Draw(image, (PreviewWidth - width) / 2, (PreviewHeight - height) / 2, width, height);
                    }
                if (avatar != null)
                    using (Picture image = Picture.Load(avatar))
                    {
                        // The render has uneven empty space around the avatar, so only its visible pixels are placed:
                        // centred in the frame, filling 90% of its height (or width).
                        var (left, top, right, bottom) = VisibleBounds(image);
                        int visibleWidth = right - left, visibleHeight = bottom - top;
                        double fit = Math.Min(PreviewHeight * 0.9 / visibleHeight, PreviewWidth * 0.9 / visibleWidth);
                        int width = (int)Math.Round(visibleWidth * fit), height = (int)Math.Round(visibleHeight * fit);
                        preview.Draw(image, (PreviewWidth - width) / 2, (PreviewHeight - height) / 2, width, height, left, top, visibleWidth, visibleHeight);
                    }
                preview.Save(path, PictureFormat.Jpeg, 92);
            }
        }

        // The smallest rectangle holding every pixel that isn't (nearly) transparent (right and bottom exclusive); the whole
        // image when none is.
        private static (int Left, int Top, int Right, int Bottom) VisibleBounds(Picture image)
        {
            int[] pixels = image.GetPixels();
            int left = image.Width, top = image.Height, right = -1, bottom = -1;
            for (int y = 0; y < image.Height; y++)
                for (int x = 0; x < image.Width; x++)
                    if (((pixels[y * image.Width + x] >> 24) & 255) > 16)
                    {
                        left = Math.Min(left, x);
                        right = Math.Max(right, x);
                        top = Math.Min(top, y);
                        bottom = y;
                    }
            return right < 0 ? (0, 0, image.Width, image.Height) : (left, top, right + 1, bottom + 1);
        }

        public const string DetailsArgument = "--workshop-details";

        // gmpublish sets the item's title but not its description, and cannot add page images. When an item is created, a
        // separate RoPorter process (see SteamPreview) sets the description from addon.json and adds the page image, since
        // signing in to Steam as Garry's Mod lasts until the process exits.
        private static async Task UpdateDetailsAsync(string folder, long id, IProgress<string> progress, CancellationToken cancellation)
        {
            progress?.Report("Setting the Workshop description and page image...");
            string self = Environment.ProcessPath;
            var result = await RunAsync(self, DetailsArgument + " " + id.ToString(CultureInfo.InvariantCulture) + " \"" + folder + "\"", cancellation,
                new[] { ("SteamAppId", "4000"), ("SteamGameId", "4000") }).ConfigureAwait(false);
            // The helper's last line says what it did, or why it failed; steam_api prints its own start-up lines before it.
            string last = (Tail(result.Value).Split('\n').LastOrDefault() ?? "").Trim().TrimEnd('.');
            if (result.Key != 0)
                progress?.Report("The Workshop description and page image could not be set (" + (last.Length > 0 ? last : "no reason given") +
                    "). Add them on the item's Workshop page instead.");
            else if (last.Length > 0)
                progress?.Report(last + ".");
        }

        public static bool IsAddon(string folder) =>
            !string.IsNullOrEmpty(folder) && File.Exists(Path.Combine(folder, "addon.json")) && Directory.Exists(Path.Combine(folder, "models"));

        // The Workshop item is kept in addon.json ("workshopid"), so it stays with the addon wherever it is copied; gmad
        // ignores the extra key. Addons uploaded before that have it in src/workshop_id.txt instead.
        private const string IdKey = "workshopid";

        public static long? PublishedId(string folder)
        {
            try
            {
                string json = Path.Combine(folder, "addon.json");
                if (File.Exists(json) && Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(json))[IdKey] is Newtonsoft.Json.Linq.JToken token &&
                    long.TryParse(token.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out long stored) && stored > 0)
                    return stored;
            }
            catch (Exception error) when (error is IOException || error is Newtonsoft.Json.JsonException)
            {
            }
            string file = Path.Combine(folder, IdFile.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(file) && long.TryParse(File.ReadAllText(file).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0
                ? id : (long?)null;
        }

        public static void SetPublishedId(string folder, long id)
        {
            string json = Path.Combine(folder, "addon.json");
            var addon = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(json));
            addon[IdKey] = id;
            string text = addon.ToString(Newtonsoft.Json.Formatting.Indented).Replace("  ", "\t");
            File.WriteAllText(json, text + "\n", new UTF8Encoding(false)); // gmad cannot parse addon.json with a byte order mark
        }

        // Packs and uploads the addon; returns its Workshop item ID. New items start hidden on the Workshop.
        public static async Task<long> PublishAsync(string folder, IProgress<string> progress, CancellationToken cancellation)
        {
            if (!IsAddon(folder))
                throw new InvalidDataException("The export folder is not a Garry's Mod addon: " + folder);
            GarrysModInstall install = GarrysModInstall.Find() ?? throw new InvalidDataException(
                "Garry's Mod was not found. Its gmad and gmpublish tools are needed to upload to the Workshop.");
            string bin = Path.Combine(install.Folder, "bin");
            // On Linux and macOS Garry's Mod's own native tools come first: gmpublish.exe in Wine cannot see the native Steam
            // client, so it always reported that Steam was not running.
            string gmad = NativeTool(bin, "gmad") ?? Path.Combine(bin, "gmad.exe"), gmpublish = NativeTool(bin, "gmpublish") ?? Path.Combine(bin, "gmpublish.exe");
            if (!File.Exists(gmad) || !File.Exists(gmpublish))
                throw new InvalidDataException("Garry's Mod's gmad.exe or gmpublish.exe is missing from " + bin + ".");
            string Argument(string tool, string path) => IsNative(tool) ? "\"" + Path.GetFullPath(path) + "\"" : Quote(path);
            string icon = Path.Combine(folder, IconFile);
            if (!File.Exists(icon))
                WriteIcon(null, icon);

            string gma = Path.Combine(Path.GetTempPath(), "roporter-" + Guid.NewGuid().ToString("N") + ".gma");
            try
            {
                progress?.Report("Packing the addon with gmad...");
                var packed = await RunAsync(gmad, "create -folder " + Argument(gmad, folder) + " -out " + Argument(gmad, gma), cancellation).ConfigureAwait(false);
                if (packed.Key != 0 || !File.Exists(gma))
                    throw new InvalidDataException("gmad could not pack the addon:\n" + Tail(packed.Value));

                long? existing = PublishedId(folder);
                progress?.Report(existing.HasValue ? "Updating Workshop item " + existing.Value + "..." : "Uploading to the Steam Workshop...");
                string arguments = existing.HasValue
                    ? "update -id " + existing.Value.ToString(CultureInfo.InvariantCulture) + " -addon " + Argument(gmpublish, gma) + " -icon " + Argument(gmpublish, icon) +
                        " -changes \"" + ChangeNote + "\""
                    : "create -icon " + Argument(gmpublish, icon) + " -addon " + Argument(gmpublish, gma);
                var published = await RunAsync(gmpublish, arguments, cancellation, SteamEnvironment(gmpublish)).ConfigureAwait(false);
                string output = published.Value;
                if (existing.HasValue)
                {
                    if (published.Key != 0 || Failed(output))
                        throw new InvalidDataException("gmpublish could not update the addon (" + SteamHint(gmpublish) + "):\n" + Tail(output));
                    // Updates replace only the addon and its icon: the description and page image were set when the item
                    // was created, and may have been edited on its Workshop page since.
                    SetPublishedId(folder, existing.Value);
                    return existing.Value;
                }
                // gmpublish creates the item ("Success! Your new item ID is ...!") before it uploads the title, icon and addon, so
                // an upload that failed after that left an empty item (0 B, no title or icon) that was reported as uploaded. The
                // item is kept (the next upload updates it instead of creating another), and the failure is reported.
                Match uid = Regex.Match(output, @"(?:new item ID is|UID:)\s*(\d+)", RegexOptions.IgnoreCase);
                if (!uid.Success && !Failed(output))
                    uid = Regex.Matches(output, @"\b(\d{6,})\b").Cast<Match>().LastOrDefault() ?? uid;
                if (!uid.Success || !long.TryParse(uid.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long id))
                    throw new InvalidDataException("gmpublish could not create the Workshop item (" + SteamHint(gmpublish) + "):\n" + Tail(output));
                SetPublishedId(folder, id);
                string upload = output.Substring(uid.Index + uid.Length);
                if (published.Key != 0 || Failed(upload))
                    throw new InvalidDataException("Workshop item " + id + " was created, but gmpublish could not upload the addon to it:\n" + Tail(upload) +
                        "\nUpload again to finish it (the same item is updated).");
                await UpdateDetailsAsync(folder, id, progress, cancellation).ConfigureAwait(false);
                return id;
            }
            finally
            {
                try
                {
                    File.Delete(gma);
                }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
                {
                }
            }
        }

        // Garry's Mod's native gmad or gmpublish on Linux (gmad_linux) or macOS (gmad_osx), or null (always on Windows).
        private static string NativeTool(string bin, string name)
        {
            if (OperatingSystem.IsWindows())
                return null;
            string suffix = OperatingSystem.IsMacOS() ? "_osx" : "_linux";
            return new[] { Path.Combine(bin, name + suffix), Path.Combine(bin, "linux64", name + suffix), Path.Combine(bin, "linux64", name),
                Path.Combine(bin, "osx64", name + suffix), Path.Combine(bin, "osx64", name) }.FirstOrDefault(File.Exists);
        }

        private static bool IsNative(string tool) => !tool.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

        // gmpublish signs in to Steam as Garry's Mod: SteamAppId tells steam_api which game it is when Steam did not start it
        // (without it, and without a steam_appid.txt beside the tool, it reports that Steam is not running). A native tool
        // also needs to find libsteam_api beside it.
        private static (string Name, string Value)[] SteamEnvironment(string tool)
        {
            var variables = new System.Collections.Generic.List<(string, string)> { ("SteamAppId", "4000"), ("SteamGameId", "4000") };
            if (IsNative(tool) && OperatingSystem.IsLinux())
            {
                string folder = Path.GetDirectoryName(tool), existing = Environment.GetEnvironmentVariable("LD_LIBRARY_PATH");
                variables.Add(("LD_LIBRARY_PATH", folder + Path.PathSeparator + Path.GetDirectoryName(folder) +
                    (string.IsNullOrEmpty(existing) ? "" : Path.PathSeparator + existing)));
            }
            return variables.ToArray();
        }

        // What to check when gmpublish could not reach Steam.
        private static string SteamHint(string tool)
        {
            string hint = "is Steam running and signed in to an account that owns Garry's Mod?";
            if (OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess)
                hint += " RoPorter is running as administrator, and a tool started from it cannot reach a Steam that is not: run RoPorter normally";
            else if (!IsNative(tool))
                hint += " Garry's Mod's native gmpublish was not found, and gmpublish.exe in Wine cannot see the native Steam client";
            return hint;
        }

        // gmpublish's failure lines ("Update failed! ...", "Failed to update addon file!", "Error opening addon!").
        private static bool Failed(string output) =>
            Regex.IsMatch(output, @"\b(error|failed|failure|couldn't|could not)\b", RegexOptions.IgnoreCase);

        // A path argument for a Valve tool (a Wine path on Linux and macOS).
        internal static string Quote(string path) => "\"" + SourceExporter.ToolPath(path) + "\"";

        internal static string Tail(string output)
        {
            string[] lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(line => !line.StartsWith("Press any key", StringComparison.OrdinalIgnoreCase)).ToArray();
            return string.Join("\n", lines.Skip(Math.Max(0, lines.Length - 12)));
        }

        // Runs a Garry's Mod tool without a window and returns its exit code and output. gmpublish waits for a key press
        // ("Press any key to continue") before it starts, so a line is sent to its input.
        internal static async Task<System.Collections.Generic.KeyValuePair<int, string>> RunAsync(string file, string arguments, CancellationToken cancellation,
            (string Name, string Value)[] environment = null)
        {
            var output = new StringBuilder();
            // Garry's Mod's gmad and gmpublish are Windows programs, run in Wine on Linux and macOS; RoPorter itself runs as it is.
            ProcessStartInfo start = file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? SourceExporter.ToolStart(file, arguments) : new ProcessStartInfo(file, arguments);
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.WorkingDirectory = Path.GetDirectoryName(file);
            start.RedirectStandardInput = true;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            using (var process = new Process { StartInfo = start, EnableRaisingEvents = true })
            {
                foreach (var variable in environment ?? new (string, string)[0])
                    process.StartInfo.EnvironmentVariables[variable.Name] = variable.Value;
                var exited = new TaskCompletionSource<bool>();
                process.OutputDataReceived += (sender, args) => { if (args.Data != null) lock (output) output.AppendLine(args.Data); };
                process.ErrorDataReceived += (sender, args) => { if (args.Data != null) lock (output) output.AppendLine(args.Data); };
                process.Exited += (sender, args) => exited.TrySetResult(true);
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                process.StandardInput.WriteLine();
                process.StandardInput.Close();
                using (cancellation.Register(() =>
                {
                    try
                    {
                        process.Kill();
                    }
                    catch (InvalidOperationException)
                    {
                    }
                }))
                    await exited.Task.ConfigureAwait(false);
                process.WaitForExit();
                cancellation.ThrowIfCancellationRequested();
                lock (output)
                    return new System.Collections.Generic.KeyValuePair<int, string>(process.ExitCode, output.ToString());
            }
        }
    }
}
