using System;
using System.IO;

namespace ES.Web.Central.Services
{
    /// <summary>
    /// Whether the navigation column is showing.
    ///
    /// One operator, one console, so this is one value stored on the box rather than a per-user
    /// preference — the same reasoning as the theme. It lives in the layout, which is inside the
    /// Blazor root, so toggling it needs no reload: the class flips and the page gets the width
    /// immediately. The file is only there so the choice survives one.
    ///
    /// Why it exists at all: several pages (the board, the KB, a card's activity) are wide, and the
    /// navigation costs 250 px of every one of them. Hiding it is cheaper than a smaller font.
    /// </summary>
    public sealed class ConsoleNav
    {
        private readonly object _sync = new object();
        private readonly string _path;

        public bool Hidden { get; private set; }

        public ConsoleNav()
        {
            _path = Environment.GetEnvironmentVariable("HARNESS_NAV_FILE") is string custom && custom.Length > 0
                ? custom
                : "/rt/appData/console_nav.txt";

            try
            {
                if (File.Exists(_path))
                    Hidden = File.ReadAllText(_path).Trim().Equals("hidden", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception exc)
            {
                Console.Error.WriteLine($"[nav] could not read {_path}: {exc.Message}");
            }
        }

        public void Set(bool hidden)
        {
            Hidden = hidden;

            lock (_sync)
            {
                try
                {
                    string dir = Path.GetDirectoryName(_path);

                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                        Directory.CreateDirectory(dir);

                    File.WriteAllText(_path, hidden ? "hidden\n" : "shown\n");
                }
                catch (Exception exc)
                {
                    // The toggle still works for this process; only the memory of it is lost.
                    Console.Error.WriteLine($"[nav] could not save {_path}: {exc.Message}");
                }
            }
        }

        public void Toggle() => Set(!Hidden);
    }
}
