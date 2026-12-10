// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace AWLauncherWpf
{
    // Detects whether the launcher runs from an MSIX package (Microsoft Store build) and
    // decides where its own log files go. The portable build is not affected: outside a
    // package every path below is exactly what it was before.
    internal static class AppPackaging
    {
        private const int AppModelErrorNoPackage = 15700; // APPMODEL_ERROR_NO_PACKAGE
        private const int ErrorInsufficientBuffer = 122;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetCurrentPackageFullName(ref int packageFullNameLength, StringBuilder packageFullName);

        private static bool? isPackaged;

        // True when the process has package identity. The install folder of a packaged app
        // (...\WindowsApps\...) is read-only, so nothing may be written next to the EXE.
        public static bool IsPackaged
        {
            get
            {
                if (isPackaged.HasValue) return isPackaged.Value;
                bool result = false;
                try
                {
                    int length = 0;
                    int rc = GetCurrentPackageFullName(ref length, null);
                    result = rc != AppModelErrorNoPackage && (rc == ErrorInsufficientBuffer || rc == 0);
                }
                catch (EntryPointNotFoundException) { }  // Windows 7: the API does not exist
                catch (DllNotFoundException) { }
                catch { }
                isPackaged = result;
                return result;
            }
        }

        // %LOCALAPPDATA%\Aucdtect Wrapper\Logs for the Store build, the program folder otherwise.
        public static string LogsDirectory
        {
            get
            {
                if (!IsPackaged) return AppDomain.CurrentDomain.BaseDirectory;
                try
                {
                    string dir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "Aucdtect Wrapper", "Logs");
                    Directory.CreateDirectory(dir);
                    return dir;
                }
                catch
                {
                    return Path.GetTempPath();
                }
            }
        }

        public static string LogFilePath(string fileName)
        {
            return Path.Combine(LogsDirectory, fileName);
        }
    }
}
