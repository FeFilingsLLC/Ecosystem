using System;
using System.IO;

namespace ES.Engine.Service
{
    /// <summary>
    /// Writes a file by way of a temporary file, so a reader never sees a
    /// half-written document and a crash mid-write cannot destroy the previous
    /// contents.
    ///
    /// File.Replace is not supported on every filesystem a service might sit on,
    /// so the fallback is delete + move.
    /// </summary>
    internal static class AtomicFile
    {
        public static void Write(string path, string contents)
        {
            string temp = path + ".tmp";

            File.WriteAllText(temp, contents);

            try
            {
                if (File.Exists(path))
                    File.Replace(temp, path, null);
                else
                    File.Move(temp, path);
            }
            catch (Exception)
            {
                if (File.Exists(path))
                    File.Delete(path);

                File.Move(temp, path);
            }
        }
    }
}
