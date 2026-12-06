using Fe.Core;
using Fe.Core.Interfaces.FileSystem;
using Fe.Core.Interfaces.Platform;
using System;
using System.IO;

namespace esengineWindowsService.Platform
{
    public class WindowsFileSystem : IFileSystem
    {
        #region constants
        private const string NO_AVAILABLE_DIR_MSG = "No available directory found";
        private const string DIR_NOT_FOUND_MSG = "Directory not found: ";
        #endregion

        #region Properties
        public PlatformOS Platform => PlatformOS.Windows;

        public string PublicDocuments => $"C:\\Users\\Public\\Documents\\SB";

        public string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        public string TempFolder => Path.Combine(LocalAppData, "Temp");

        public string Desktop => $"C:\\Users\\{Environment.UserName}\\Desktop";

        public string Root => "C:\\";
        public string Executables => $"{Environment.CurrentDirectory}";
        #endregion

        #region Events
        public event FileSystemChangedHandler FileSystemChanged;
        #endregion

        #region Methods
        public bool CheckExistingDirectory(CommonDir parentDir, string relPath, bool throwIfNotExist)
        {
            string dir = GetByKey(parentDir);
            dir = Path.Combine(dir, relPath);
            if (!Directory.Exists(dir))
                if (throwIfNotExist)
                    throw new Exception(DIR_NOT_FOUND_MSG + dir);

            return true;
        }

        public bool DeleteDirectory(CommonDir parentDir, string relPath, bool throwOnNotExist)
        {
            if (!CheckExistingDirectory(parentDir, relPath, throwOnNotExist))
                return false;

            string dir = "";

            try
            {
                dir = Path.Combine(GetByKey(parentDir), relPath);

                Directory.Delete(dir, true);
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to delete directory {dir} : {exc.Message}");

                return false;
            }

            return true;
        }

        public bool MoveDirectory(CommonDir parentDir, string relPath, string newRelPath, bool throwOnNotExist)
        {
            if (!CheckExistingDirectory(parentDir, relPath, throwOnNotExist))
                return false;

            string dir = "";
            string newDir = "";

            try
            {
                dir = Path.Combine(GetByKey(parentDir), relPath);
                newDir = Path.Combine(GetByKey(parentDir), newRelPath);

                Directory.Move(dir, newDir);
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to delete directory {dir} : {exc.Message}");

                return false;
            }

            return true;
        }

        private string GetByKey(CommonDir parentDir)
        {
            switch (parentDir)
            {
                case CommonDir.Root:
                    return Root;
                case CommonDir.Desktop:
                    return Desktop;
                case CommonDir.LocalAppData:
                    return LocalAppData;
                case CommonDir.PublicDocuments:
                    return PublicDocuments;
                case CommonDir.TempFolder:
                    return TempFolder;
                default:
                    break;

            }

            throw new Exception(NO_AVAILABLE_DIR_MSG);
        }
        #endregion
    }
}
