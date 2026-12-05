using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.FileSystem;
using Fe.Core.IO;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.IO;

namespace ES.Routine.Manager
{
    /// <summary>
    /// The NAMES a routine may send a notification to, read from the same <c>NotifyConfig.cfg</c> the Notify
    /// handler uses.
    ///
    /// ⚠️ Names only, never addresses: an address is a credential for a channel (a webhook URL is all anyone
    /// needs to post to it), so it must not travel to a console, into a routine, or into a validation message.
    /// The Notify handler's own comment says the same thing from the other side.
    ///
    /// ⚠️ Read from the file the handler reads rather than a copy, so a target the operator added by editing
    /// the file is offerable and validatable with no redeploy — and a target that has been REMOVED is caught
    /// at save time instead of at 07:00.
    /// </summary>
    public static class NotifyTargets
    {
        public const string FILE_NAME = "NotifyConfig.cfg";
        public const string TARGETS_KEY = "Targets";

        public static IList<string> Names()
        {
            List<string> names = new List<string>();

            try
            {
                string path = PathFor();

                if (path == null || !Files.TryReadFile(path, out string content, false))
                    return names;

                Configuration config = Configuration.Parser.ParseJson(content);

                foreach (ConfigPair pair in config.Pairs)
                {
                    if (pair == null || !string.Equals(pair.Key, TARGETS_KEY, StringComparison.OrdinalIgnoreCase))
                        continue;

                    foreach (string entry in (pair.Value ?? string.Empty).Split(';'))
                    {
                        if (string.IsNullOrWhiteSpace(entry))
                            continue;

                        // name=transport:address — '=' between the name and the destination, NOT ':', because
                        // an address is a URL and is full of colons.
                        int separator = entry.IndexOf('=');

                        if (separator > 0)
                            names.Add(entry.Substring(0, separator).Trim());
                    }
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Could not read the notify targets from {FILE_NAME}", exc);
            }

            return names;
        }

        public static string PathFor()
        {
            try
            {
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();

                return fs == null ? null : Path.Combine(fs.LocalAppData, FILE_NAME);
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
