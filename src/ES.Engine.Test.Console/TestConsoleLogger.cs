using Fe.Core.Interfaces;
using Fe.Core.Interfaces.Logging;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ES.Engine.Test.Console
{
    internal class TestConsoleLogger : ILogger
    {
        #region Properties
        public LoggingLevel Level { get => throw new NotImplementedException(); set => throw new NotImplementedException(); }
        public bool Enabled { get => throw new NotImplementedException(); set => throw new NotImplementedException(); }
        public string Identifier { get => throw new NotImplementedException(); set => throw new NotImplementedException(); }

        public string LLID => throw new NotImplementedException();
        #endregion

        #region Events
        public event LogEntry LogEntered;
        #endregion

        #region Methods
        public void Debug(string msg)
        {
            throw new NotImplementedException();
        }

        public void Debug(Exception exc)
        {
            throw new NotImplementedException();
        }

        public void Debug(ISerializable obj)
        {
            throw new NotImplementedException();
        }

        public void Debug(string msg, Exception exc)
        {
            throw new NotImplementedException();
        }

        public void Error(string msg)
        {
            throw new NotImplementedException();
        }

        public void Error(Exception exc)
        {
            throw new NotImplementedException();
        }

        public void Error(ISerializable obj)
        {
            throw new NotImplementedException();
        }

        public void Error(string msg, Exception exc)
        {
            throw new NotImplementedException();
        }

        public void Info(string msg)
        {
            throw new NotImplementedException();
        }

        public void Info(Exception exc)
        {
            throw new NotImplementedException();
        }

        public void Info(ISerializable obj)
        {
            throw new NotImplementedException();
        }

        public void Info(string msg, Exception exc)
        {
            throw new NotImplementedException();
        }

        public void Verbose(string msg)
        {
            throw new NotImplementedException();
        }

        public void Verbose(Exception exc)
        {
            throw new NotImplementedException();
        }

        public void Verbose(ISerializable obj)
        {
            throw new NotImplementedException();
        }

        public void Verbose(string msg, Exception exc)
        {
            throw new NotImplementedException();
        }

        public void Warn(string msg)
        {
            throw new NotImplementedException();
        }

        public void Warn(Exception exc)
        {
            throw new NotImplementedException();
        }

        public void Warn(ISerializable obj)
        {
            throw new NotImplementedException();
        }

        public void Warn(string msg, Exception exc)
        {
            throw new NotImplementedException();
        }

        private void WriteToConsoleAndFile(LoggingLevel level, string msg, Exception? exc = null)
        {
            StringBuilder logEntry = new StringBuilder();

            // Write to console
            logEntry.Append($"[{level}] {msg}");
            if (exc != null)
                logEntry.Append($" | Exception: {exc.Message}\n{exc.StackTrace}");

            System.Console.WriteLine(logEntry.ToString());

            // Write to file
            string logFilePath = "test_console_log.txt";

            // Write to file with timestamp
            using (var writer = new StreamWriter(logFilePath, true))
                writer.WriteLine($"[{DateTime.Now}] {logEntry}");
        }
        #endregion
    }
}
