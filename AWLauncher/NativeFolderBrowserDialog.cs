// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace AWLauncherWpf
{
    // Native (Vista+) "select folder" dialog built directly on top of the Windows
    // shell's IFileOpenDialog COM interface with the FOS_PICKFOLDERS option. Gives
    // the exact same modern Explorer-style picker as Ookii.Dialogs.Wpf or WinForms'
    // FolderBrowserDialog, but needs no NuGet package and no extra DLL next to the
    // exe - it's plain COM interop against shell32, which ships with every Windows
    // install (same principle as the rest of this build: nothing beyond the OS itself).
    internal static class NativeFolderBrowserDialog
    {
        public static string Show(Window owner, string title, string initialFolder = null, string selectName = null)
        {
            var dialog = (IFileOpenDialog)new FileOpenDialogRCW();
            IShellItem result = null;
            try
            {
                dialog.SetOptions(FOS.FOS_PICKFOLDERS | FOS.FOS_FORCEFILESYSTEM | FOS.FOS_PATHMUSTEXIST);
                if (!string.IsNullOrEmpty(title))
                    dialog.SetTitle(title);

                // Optional: start in the folder currently typed in the settings field.
                // Environment variables are expanded; a missing folder is silently ignored.
                if (!string.IsNullOrWhiteSpace(initialFolder))
                {
                    IShellItem startItem = null;
                    try
                    {
                        string start = Environment.ExpandEnvironmentVariables(initialFolder.Trim());
                        while (!string.IsNullOrEmpty(start) && !System.IO.Directory.Exists(start))
                            start = System.IO.Path.GetDirectoryName(start);
                        if (!string.IsNullOrEmpty(start))
                        {
                            Guid shellItemGuid = typeof(IShellItem).GUID;
                            if (SHCreateItemFromParsingName(start, IntPtr.Zero, ref shellItemGuid, out startItem) == 0 && startItem != null)
                            {
                                dialog.SetFolder(startItem);
                                // Pre-select the entry (e.g. the previously picked album) inside that folder.
                                if (!string.IsNullOrEmpty(selectName))
                                    dialog.SetFileName(selectName);
                            }
                        }
                    }
                    catch { }
                    finally { if (startItem != null) Marshal.ReleaseComObject(startItem); }
                }

                IntPtr ownerHandle = owner != null ? new WindowInteropHelper(owner).Handle : IntPtr.Zero;

                // [PreserveSig] gives us the raw HRESULT instead of an exception -
                // the user cancelling the dialog comes back as
                // HRESULT_FROM_WIN32(ERROR_CANCELLED), which we just treat as "no selection".
                int hr = dialog.Show(ownerHandle);
                if (hr != 0) return null;

                dialog.GetResult(out result);
                result.GetDisplayName(SIGDN.SIGDN_FILESYSPATH, out IntPtr pathPtr);
                try
                {
                    return Marshal.PtrToStringUni(pathPtr);
                }
                finally
                {
                    Marshal.FreeCoTaskMem(pathPtr);
                }
            }
            finally
            {
                if (result != null) Marshal.ReleaseComObject(result);
                Marshal.ReleaseComObject(dialog);
            }
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int SHCreateItemFromParsingName(
            [MarshalAs(UnmanagedType.LPWStr)] string pszPath, IntPtr pbc, ref Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItem ppv);

        [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
        private class FileOpenDialogRCW
        {
        }

        [ComImport, Guid("d57c7288-d4ad-4768-be02-9d969532d960"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOpenDialog
        {
            // IModalWindow
            [PreserveSig] int Show(IntPtr parent);

            // IFileDialog
            void SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);
            void SetFileTypeIndex(uint iFileType);
            void GetFileTypeIndex(out uint piFileType);
            void Advise(IntPtr pfde, out uint pdwCookie);
            void Unadvise(uint dwCookie);
            void SetOptions(FOS fos);
            void GetOptions(out FOS pfos);
            void SetDefaultFolder(IShellItem psi);
            void SetFolder(IShellItem psi);
            void GetFolder(out IShellItem ppsi);
            void GetCurrentSelection(out IShellItem ppsi);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetFileName(out IntPtr pszName);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
            void GetResult(out IShellItem ppsi);
            void AddPlace(IShellItem psi, uint fdap);
            void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
            void Close(int hr);
            void SetClientGuid(ref Guid guid);
            void ClearClientData();
            void SetFilter(IntPtr pFilter);

            // IFileOpenDialog
            void GetResults(out IntPtr ppenum);
            void GetSelectedItems(out IntPtr ppsai);
        }

        [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
            void GetParent(out IShellItem ppsi);
            void GetDisplayName(SIGDN sigdnName, out IntPtr ppszName);
            void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
            void Compare(IShellItem psi, uint hint, out int piOrder);
        }

        [Flags]
        private enum FOS : uint
        {
            FOS_PICKFOLDERS = 0x00000020,
            FOS_FORCEFILESYSTEM = 0x00000040,
            FOS_PATHMUSTEXIST = 0x00000800,
        }

        private enum SIGDN : uint
        {
            SIGDN_FILESYSPATH = 0x80058000,
        }
    }
}
