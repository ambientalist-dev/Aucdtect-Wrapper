// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;
using System.Security.Cryptography;

namespace AWLauncherWpf
{
    // Takc.exe is not part of Aucdtect Wrapper and is never copied or shipped by it (portable ZIP
    // and Microsoft Store package alike). The user may point the launcher at their own copy, for
    // example Applications\Takc.exe from the original TAK 2.3.3 download. The chosen path is
    // handed to every AW.exe process through the AW_TAKC_PATH environment variable and takes
    // priority over tools\Takc.exe and a Takc.exe next to AW.exe. AW.py reads the variable once,
    // when the process starts, so a changed choice applies to the next started process.
    internal static class TakcLocator
    {
        public const string EnvironmentVariableName = "AW_TAKC_PATH";
        public const string FileName = "Takc.exe";

        // SHA-256 of Applications\Takc.exe in the original TAK 2.3.3 archive. Only a hint:
        // another file is accepted, the user just gets a notice.
        public const string KnownSha256Version233 = "a78a96a6fb7c0a83dfa6d2ed9156f11a51a5f1deed97187c18b24def82dbc195";

        private static string ApplicationDirectory
        {
            get { return AppDomain.CurrentDomain.BaseDirectory; }
        }

        // Stored text (relative to the program folder, or absolute) -> full path; "" when empty/invalid.
        public static string ResolveStoredPath(string stored)
        {
            if (string.IsNullOrWhiteSpace(stored)) return "";
            try
            {
                string text = Environment.ExpandEnvironmentVariables(stored.Trim().Trim('"'));
                if (!Path.IsPathRooted(text)) text = Path.Combine(ApplicationDirectory, text);
                return Path.GetFullPath(text);
            }
            catch
            {
                return "";
            }
        }

        // Full path -> what is written to the settings. Portable build: a path inside the program
        // folder is stored relative, so the setting survives moving the folder. Store build and
        // paths outside the program folder: absolute.
        public static string ToStoredPath(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath)) return "";
            try
            {
                string full = Path.GetFullPath(fullPath);
                if (AppPackaging.IsPackaged) return full;
                string root = Path.GetFullPath(ApplicationDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && full.Length > root.Length)
                    return full.Substring(root.Length);
                return full;
            }
            catch
            {
                return fullPath;
            }
        }

        // Empty input clears the setting. Otherwise the file must exist and be named Takc.exe.
        public static bool TryNormalize(string input, out string stored)
        {
            stored = "";
            if (string.IsNullOrWhiteSpace(input)) return true;
            string full = ResolveStoredPath(input);
            if (!IsUsableFile(full)) return false;
            stored = ToStoredPath(full);
            return true;
        }

        public static bool IsUsableFile(string fullPath)
        {
            try
            {
                return !string.IsNullOrEmpty(fullPath)
                    && string.Equals(Path.GetFileName(fullPath), FileName, StringComparison.OrdinalIgnoreCase)
                    && File.Exists(fullPath);
            }
            catch
            {
                return false;
            }
        }

        // true when the file is the original 2.3.3 build; false when it differs or cannot be read.
        public static bool MatchesKnownOriginal(string fullPath)
        {
            try
            {
                using (var stream = File.OpenRead(fullPath))
                using (var sha = SHA256.Create())
                {
                    byte[] hash = sha.ComputeHash(stream);
                    var text = new System.Text.StringBuilder(hash.Length * 2);
                    foreach (byte b in hash) text.Append(b.ToString("x2"));
                    return string.Equals(text.ToString(), KnownSha256Version233, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch
            {
                return false;
            }
        }

        // Publishes the choice to every AW.exe the launcher starts from now on (they inherit the
        // launcher's environment). An unusable or empty choice removes the variable.
        public static void Apply(string stored)
        {
            string full = ResolveStoredPath(stored);
            try
            {
                Environment.SetEnvironmentVariable(EnvironmentVariableName, IsUsableFile(full) ? full : null);
            }
            catch { }
        }

        public static string CurrentEnvironmentValue()
        {
            try { return Environment.GetEnvironmentVariable(EnvironmentVariableName) ?? ""; }
            catch { return ""; }
        }
    }
}
