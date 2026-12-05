using Fe.Core.Interfaces.FileSystem;
using Fe.Core.Interfaces.Platform;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ES.Engine.Test.Console
{
    internal class TestConsoleFileSystem : IFileSystem
    {
        public PlatformOS Platform => PlatformOS.Windows;

        public string PublicDocuments => @"./PublicDocuments";

        public string LocalAppData => @"./LocalAppData";

        public string TempFolder => @"./TempFolder";
        public string Desktop => @"./Desktop";

        public string Root => @"./Root";

        public string Executables => @"./Executables";
        public event FileSystemChangedHandler FileSystemChanged;
        public TestConsoleFileSystem()
        {
            // Ensure all directories exist
            Directory.CreateDirectory(PublicDocuments);
            Directory.CreateDirectory(LocalAppData);
            Directory.CreateDirectory(TempFolder);
            Directory.CreateDirectory(Desktop);
            Directory.CreateDirectory(Root);
            Directory.CreateDirectory(Executables);
        }
        public bool CheckExistingDirectory(CommonDir parentDir, string relPath, bool throwIfNotExist)
        {
            return Directory.Exists(Path.Combine(GetFullPath(parentDir), relPath));
        }

        public bool DeleteDirectory(CommonDir parentDir, string relPath, bool throwOnNotExist)
        {
            string fullPath = Path.Combine(GetFullPath(parentDir), relPath);
            if (!Directory.Exists(fullPath))
            {
                if (throwOnNotExist)
                {
                    throw new DirectoryNotFoundException($"Directory not found: {fullPath}");
                }
                else
                {
                    return false;
                }
            }
            Directory.Delete(fullPath, true);
            return true;
        }

        public bool MoveDirectory(CommonDir parentDir, string relPath, string newRelPath, bool throwOnNotExist)
        {
            string fullPath = Path.Combine(GetFullPath(parentDir), relPath);
            string newFullPath = Path.Combine(GetFullPath(parentDir), newRelPath);
            if (!Directory.Exists(fullPath))
            {
                if (throwOnNotExist)
                {
                    throw new DirectoryNotFoundException($"Directory not found: {fullPath}");
                }
                else
                {
                    return false;
                }
            }
            Directory.Move(fullPath, newFullPath);
            return true;
        }

        private string GetFullPath(CommonDir parentDir)
        {
            return parentDir switch
            {
                CommonDir.PublicDocuments => PublicDocuments,
                CommonDir.LocalAppData => LocalAppData,
                CommonDir.TempFolder => TempFolder,
                CommonDir.Desktop => Desktop,
                CommonDir.Root => Root,
                CommonDir.Executables => Executables,
                _ => throw new ArgumentException($"Unknown CommonDir value: {parentDir}")
            };
        }
    }
}
