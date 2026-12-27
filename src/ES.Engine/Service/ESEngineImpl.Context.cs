using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.FileSystem;
using Fe.Proto.Config;
using System;
using System.Collections.Generic;
using System.IO;

namespace ES.Engine.Service
{
    /// <summary>
    /// The context window's settings, and the one place the engine writes its own configuration down.
    /// </summary>
    public partial class ESEngineImpl
    {
        /// <summary>The window assumed for a connection that declares none.</summary>
        internal static int ContextWindowSetting() =>
            ParseSetting(ConfigurationValue(EngineContext.WINDOW_SETTING, string.Empty), EngineContext.DEFAULT_WINDOW);

        /// <summary>The share of the window at which a run summarises what came before.</summary>
        internal static int SummariseUpperSetting() =>
            EngineContext.ClampPercent(
                ParseSetting(ConfigurationValue(EngineContext.UPPER_SETTING, string.Empty), EngineContext.DEFAULT_UPPER_PERCENT),
                EngineContext.DEFAULT_UPPER_PERCENT);

        /// <summary>And the share the summary aims for, so the next stretch of the run has room.</summary>
        internal static int SummariseTargetSetting() =>
            EngineContext.ClampPercent(
                ParseSetting(ConfigurationValue(EngineContext.TARGET_SETTING, string.Empty), EngineContext.DEFAULT_TARGET_PERCENT),
                EngineContext.DEFAULT_TARGET_PERCENT);

        /// <summary>
        /// The engine's proxy entry the summariser should use, or empty for the agent's own connection.
        ///
        /// Empty is the default on purpose: the model doing the work is the one that knows what matters in
        /// the work, and it is already reachable and paid for. The setting exists for the day that stops
        /// being true — a big agent on a small window, or a connection that is down.
        /// </summary>
        internal static string SummariseModelSetting() => ConfigurationValue(EngineContext.MODEL_SETTING, string.Empty).Trim();

        /// <summary>
        /// How large an attached image may be as a FILE before the engine shrinks it to fit.
        ///
        /// Editable in the console beside the context settings, because it is a judgement about the estate
        /// rather than a constant of the code: the owner's LAN model and a hosted model want different
        /// ceilings, and the right value moves as image costs change.
        /// </summary>
        internal static int ImageMaxBytesSetting()
        {
            int value = ParseSetting(ConfigurationValue(EngineContext.IMAGE_MAX_SETTING, string.Empty),
                                     EngineContext.DEFAULT_IMAGE_MAX_BYTES);

            return value > 0 ? value : EngineContext.DEFAULT_IMAGE_MAX_BYTES;
        }

        /// <summary>
        /// How large an agent's MEMORY FILE may be as a FILE, before a write is refused.
        ///
        /// ⚠️ Same shape as the image cap, and the same reason for the fallback: a value of 0, blank or
        /// nonsense falls back to the literal default rather than becoming a ZERO-BYTE cap — which would
        /// refuse every write and read as a memory the engine cannot hold rather than a typo in a config
        /// field.
        /// </summary>
        internal static int MemoryMaxBytesSetting()
        {
            int value = ParseSetting(ConfigurationValue(EngineContext.MEMORY_MAX_SETTING, string.Empty),
                                     EngineContext.DEFAULT_MEMORY_MAX_BYTES);

            return value > 0 ? value : EngineContext.DEFAULT_MEMORY_MAX_BYTES;
        }

        static int ParseSetting(string value, int fallback) =>
            int.TryParse((value ?? string.Empty).Trim(), out int parsed) ? parsed : fallback;

        /// <summary>
        /// Write the engine's configuration back to its own file.
        ///
        /// ⚠️ This exists because <see cref="SetConfig"/> did not have it. Values set through the console
        /// lived in memory and were gone at the next restart — and this engine is restarted by every
        /// deploy, so "editable in the web client" was a promise the engine did not keep. A setting that
        /// silently reverts is worse than one that was never offered.
        ///
        /// Returns false with a reason when the file cannot be written, so the caller can say the value is
        /// for this process only rather than report a success that will not survive.
        /// </summary>
        internal static bool SaveConfig(out string error)
        {
            error = null;

            try
            {
                IFileSystem fs = ClassRegistry.GetStaticInstance<IFileSystem>();
                string path = Path.Combine(fs.LocalAppData, CONFIG_FILE_NAME);

                Configuration configuration = new Configuration();

                lock (_configuration)
                {
                    foreach (KeyValuePair<string, string> pair in _configuration)
                        configuration.Pairs.Add(new ConfigPair() { Key = pair.Key, Value = pair.Value });
                }

                // Written beside the file and moved over it: a crash part-way through must not leave the
                // engine with half a configuration, because the next start would read it and lose settings
                // that were there a moment ago.
                string staging = path + ".tmp";

                File.WriteAllText(staging, configuration.ToString());

                if (File.Exists(path))
                    File.Delete(path);

                File.Move(staging, path);

                return true;
            }
            catch (Exception exc)
            {
                error = exc.Message;

                Logging.Error("Failed to write the engine configuration file", exc);

                return false;
            }
        }
    }
}