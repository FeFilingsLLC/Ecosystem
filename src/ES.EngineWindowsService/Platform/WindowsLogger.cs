using Fe.Core;
using Fe.Core.Interfaces;
using Fe.Core.Interfaces.Logging;
using System;

namespace esengineWindowsService.Platform
{
    public class WindowsLogger : IdentifiableBase, ILogger
    {
        #region Properties
        public LoggingLevel Level { get; set; } = LoggingLevel.Info;

        public bool Enabled { get; set; } = true;

        public string AppName => AppDomain.CurrentDomain.FriendlyName;
        #endregion

        #region Events
        public event LogEntry LogEntered;
        #endregion

        #region Methods
        public void Debug(string msg)
        {
            if (!Enabled || Level > LoggingLevel.Debug) return;

            WriteToConsole(LoggingLevel.Debug, msg);
        }

        public void Debug(Exception exc)
        {
            if (!Enabled || Level > LoggingLevel.Debug) return;

            WriteToConsole(LoggingLevel.Debug, $"{exc.Message}\n{exc.StackTrace}");
        }

        public void Debug(ISerializable obj)
        {
            if (!Enabled || Level > LoggingLevel.Debug) return;

            WriteToConsole(LoggingLevel.Debug, obj.SerializedOutput);
        }

        public void Debug(string msg, Exception exc)
        {
            if (!Enabled || Level > LoggingLevel.Debug) return;

            WriteToConsole(LoggingLevel.Debug, $"{msg} - {exc.Message}\n{exc.StackTrace}");
        }

        public void Error(string msg)
        {
            if (!Enabled || Level > LoggingLevel.Error) return;

            WriteToConsole(LoggingLevel.Error, msg);
        }

        public void Error(Exception exc)
        {
            if (!Enabled || Level > LoggingLevel.Error) return;

            WriteToConsole(LoggingLevel.Error, $"{exc.Message}\n{exc.StackTrace}");
        }

        public void Error(ISerializable obj)
        {
            if (!Enabled || Level > LoggingLevel.Error) return;

            WriteToConsole(LoggingLevel.Error, obj.SerializedOutput);
        }

        public void Error(string msg, Exception exc)
        {
            if (!Enabled || Level > LoggingLevel.Error) return;

            WriteToConsole(LoggingLevel.Error, $"{msg} - {exc.Message}\n{exc.StackTrace}");

        }

        public void Info(string msg)
        {
            if (!Enabled || Level > LoggingLevel.Info) return;

            WriteToConsole(LoggingLevel.Info, msg);
        }

        public void Info(Exception exc)
        {
            if (!Enabled || Level > LoggingLevel.Info) return;

            WriteToConsole(LoggingLevel.Info, $"{exc.Message}\n{exc.StackTrace}");
        }

        public void Info(ISerializable obj)
        {
            if (!Enabled || Level > LoggingLevel.Info) return;

            WriteToConsole(LoggingLevel.Info, obj.SerializedOutput);
        }

        public void Info(string msg, Exception exc)
        {
            if (!Enabled || Level > LoggingLevel.Info) return;

            WriteToConsole(LoggingLevel.Info, $"{exc.Message}\n{exc.StackTrace}");
        }

        public void Verbose(string msg)
        {
            if (!Enabled || Level > LoggingLevel.Verbose) return;

            WriteToConsole(LoggingLevel.Verbose, msg);
        }

        public void Verbose(Exception exc)
        {
            if (!Enabled || Level > LoggingLevel.Verbose) return;

            WriteToConsole(LoggingLevel.Verbose, $"{exc.Message}\n{exc.StackTrace}");
        }

        public void Verbose(ISerializable obj)
        {
            if (!Enabled || Level > LoggingLevel.Verbose) return;

            WriteToConsole(LoggingLevel.Verbose, obj.SerializedOutput);
        }

        public void Verbose(string msg, Exception exc)
        {
            if (!Enabled || Level > LoggingLevel.Verbose) return;

            WriteToConsole(LoggingLevel.Verbose, $"{msg} - {exc.Message}\n{exc.StackTrace}");
        }

        public void Warn(string msg)
        {
            if (!Enabled || Level > LoggingLevel.Warn) return;

            WriteToConsole(LoggingLevel.Warn, msg);
        }

        public void Warn(Exception exc)
        {
            if (!Enabled || Level > LoggingLevel.Warn) return;

            WriteToConsole(LoggingLevel.Warn, $"{exc.Message}\n{exc.StackTrace}");
        }

        public void Warn(ISerializable obj)
        {
            if (!Enabled || Level > LoggingLevel.Warn) return;

            WriteToConsole(LoggingLevel.Info, obj.SerializedOutput);
        }

        public void Warn(string msg, Exception exc)
        {
            if (!Enabled || Level > LoggingLevel.Warn) return;

            string entry = $"{exc.Message}\n{exc.StackTrace}";

            WriteToConsole(LoggingLevel.Warn, entry);
        }

        private void WriteToConsole(LoggingLevel level, string msg)
        {
            string entry = $"{AppName} | {level.ToString().ToUpperInvariant().Substring(0, 4)} | {msg}";

            Console.WriteLine(entry);

            FireLogEntered(level, entry);
        }

        private void FireLogEntered(LoggingLevel level, string msg)
        {
            try
            {
                LogEntered?.Invoke(level, msg);
            }
            catch { }
        }
        #endregion
    }
}
