using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ES.Web.Central.Services
{
    public sealed record ThemeChoice(string Id, string Name, string Note);

    /// <summary>
    /// Which look the console wears, and the list it may choose from.
    ///
    /// The console is single-operator, so "the theme" is one value, not a per-user preference to be
    /// plumbed through cookies or a profile system. It is stored on the box (one small file) and read
    /// while the shell page is rendered — which is why a theme survives a reload with no JavaScript
    /// holding it: the choice is already in the HTML the server sends.
    ///
    /// A name that is not in the list is refused rather than written, so a hand-edited file cannot
    /// leave the console with a theme no stylesheet defines.
    /// </summary>
    public sealed class ThemeState
    {
        public static readonly IReadOnlyList<ThemeChoice> Themes = new[]
        {
            new ThemeChoice("dark", "Dark", "The original: near-black panels, blue accent, no ornament."),
            new ThemeChoice("light", "Light", "Paper and daylight — white panels, soft shadows, for a bright room."),
            new ThemeChoice("steel", "Steel", "Brushed gunmetal with machined bevels and uppercase headings."),
            new ThemeChoice("wood", "Wood", "Walnut, leather and brass; serif headings, warm light."),
            new ThemeChoice("marble", "Marble", "Pale stone, thin veins, teal ink; serif headings."),
            new ThemeChoice("minecraft", "Minecraft", "Stone blocks, chunky inventory bevels, grass green."),
            new ThemeChoice("cyberpunk", "CyberPunk", "Neon on glass: magenta and cyan over a grid."),
            new ThemeChoice("forest", "Forest", "Moss, bark and canopy light; serif headings."),
            new ThemeChoice("steampunk", "Steampunk", "Brass plates, rivets and gauge-dial headings."),
            new ThemeChoice("kawaii", "Kawaii", "Pastel pink panels, bows and rounded ribbon edges."),
            new ThemeChoice("alien", "Alien Abduction", "Tractor-beam green on a night field, star-dotted."),
            new ThemeChoice("space", "Space", "Vacuum black, starfield, instrument blue."),
            new ThemeChoice("cobalt", "Cobalt", "Deep cobalt lacquer with cold silver type."),
            new ThemeChoice("xp", "XP", "Pale blue-silver desktop chrome with rounded title bars."),
            new ThemeChoice("dos", "DOS", "Black screen, phosphor green type, scanlines."),
            new ThemeChoice("masonry", "Masonry", "Rough dry-stone and mortar, warm grey, chiselled edges."),
            new ThemeChoice("cartoon", "Cartoon", "Flat cel-shaded colour, thick black outlines, hard offset shadows."),
            new ThemeChoice("christmas", "Christmas", "Pine green and knitted wool, crimson and gold, snow-dusted."),
        };

        private readonly object _sync = new object();
        private readonly string _path;

        public string Current { get; private set; } = "dark";

        public ThemeState()
        {
            _path = Environment.GetEnvironmentVariable("HARNESS_THEME_FILE") is string custom && custom.Length > 0
                ? custom
                : "/rt/appData/console_theme.txt";

            try
            {
                if (File.Exists(_path))
                {
                    string stored = File.ReadAllText(_path).Trim().ToLowerInvariant();

                    if (IsKnown(stored))
                        Current = stored;
                }
            }
            catch (Exception exc)
            {
                Console.Error.WriteLine($"[theme] could not read {_path}: {exc.Message}");
            }
        }

        public static bool IsKnown(string id) =>
            !string.IsNullOrWhiteSpace(id) && Themes.Any(t => t.Id == id.Trim().ToLowerInvariant());

        public void Select(string id)
        {
            if (!IsKnown(id)) return;

            string name = id.Trim().ToLowerInvariant();

            lock (_sync)
            {
                try
                {
                    string dir = Path.GetDirectoryName(_path);

                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                        Directory.CreateDirectory(dir);

                    File.WriteAllText(_path, name + "\n");
                }
                catch (Exception exc)
                {
                    // A box that cannot persist the choice still SHOWS it for this process; say why.
                    Console.Error.WriteLine($"[theme] could not save {_path}: {exc.Message}");
                }

                Current = name;
            }
        }
    }
}
