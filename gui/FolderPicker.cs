using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace NasToolsGui
{
    public static class FolderPicker
    {
        private const uint FOS_PICKFOLDERS = 0x00000020;
        private const uint FOS_FORCEFILESYSTEM = 0x00000040;
        private const uint FOS_PATHMUSTEXIST = 0x00000800;
        private const uint SIGDN_FILESYSPATH = 0x80058000;
        private const int ERROR_CANCELLED = unchecked((int)0x800704C7);

        public static string PickFolder(string initialPath, string title)
        {
            string selectedPath = null;
            Exception threadException = null;

            var t = new Thread(delegate()
            {
                try
                {
                    selectedPath = ShowDialogInternal(initialPath, title);
                }
                catch (Exception ex)
                {
                    threadException = ex;
                }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            t.Join();

            if (threadException != null)
            {
                throw threadException;
            }
            return selectedPath;
        }

        private static string ShowDialogInternal(string initialPath, string title)
        {
            IFileOpenDialog dialog = null;
            IShellItem folderItem = null;
            IShellItem resultItem = null;

            using (var owner = new Form())
            {
                owner.Text = "NasTools Folder Picker";
                owner.ShowInTaskbar = false;
                owner.FormBorderStyle = FormBorderStyle.None;
                owner.StartPosition = FormStartPosition.Manual;
                owner.Location = new System.Drawing.Point(-32000, -32000);
                owner.Size = new System.Drawing.Size(1, 1);
                owner.TopMost = true;
                owner.Show();
                owner.Activate();

                try
                {
                    dialog = (IFileOpenDialog)new FileOpenDialogClass();
                    uint options;
                    dialog.GetOptions(out options);
                    dialog.SetOptions(options | FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST);

                    if (!string.IsNullOrWhiteSpace(title))
                    {
                        dialog.SetTitle(title);
                    }

                    if (!string.IsNullOrWhiteSpace(initialPath) && Directory.Exists(initialPath))
                    {
                        Guid iidShellItem = new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE");
                        object itemObj;
                        int hrItem = SHCreateItemFromParsingName(initialPath, IntPtr.Zero, ref iidShellItem, out itemObj);
                        if (hrItem == 0 && itemObj != null)
                        {
                            folderItem = (IShellItem)itemObj;
                            dialog.SetFolder(folderItem);
                        }
                    }

                    int hr = dialog.Show(owner.Handle);
                    if (hr == ERROR_CANCELLED)
                    {
                        return null;
                    }
                    if (hr != 0)
                    {
                        Marshal.ThrowExceptionForHR(hr);
                    }

                    dialog.GetResult(out resultItem);
                    if (resultItem == null) return null;

                    string path;
                    resultItem.GetDisplayName(SIGDN_FILESYSPATH, out path);
                    return path;
                }
                finally
                {
                    if (resultItem != null) Marshal.ReleaseComObject(resultItem);
                    if (folderItem != null) Marshal.ReleaseComObject(folderItem);
                    if (dialog != null) Marshal.ReleaseComObject(dialog);
                    owner.Close();
                }
            }
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int SHCreateItemFromParsingName(
            [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
            IntPtr pbc,
            ref Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out object ppv);

        [ComImport]
        [Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
        private class FileOpenDialogClass
        {
        }

        [ComImport]
        [Guid("D57C7288-D4AD-4768-BE02-9D969532D960")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOpenDialog
        {
            [PreserveSig] int Show(IntPtr hwndOwner);
            void SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);
            void SetFileTypeIndex(uint iFileType);
            void GetFileTypeIndex(out uint piFileType);
            void Advise(IntPtr pfde, out uint pdwCookie);
            void Unadvise(uint dwCookie);
            void SetOptions(uint fos);
            void GetOptions(out uint pfos);
            void SetDefaultFolder(IShellItem psi);
            void SetFolder(IShellItem psi);
            void GetFolder(out IShellItem ppsi);
            void GetCurrentSelection(out IShellItem ppsi);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
            void GetResult(out IShellItem ppsi);
            void AddPlace(IShellItem psi, int fdap);
            void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
            void Close(int hr);
            void SetClientGuid(ref Guid guid);
            void ClearClientData();
            void SetFilter(IntPtr pFilter);
            void GetResults(out IntPtr ppenum);
            void GetSelectedItems(out IntPtr ppsai);
        }

        [ComImport]
        [Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
            void GetParent(out IShellItem ppsi);
            void GetDisplayName(uint sigdnName, [MarshalAs(UnmanagedType.LPWStr)] out string ppszName);
            void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
            void Compare(IShellItem psi, uint hint, out int piOrder);
        }
    }
}
