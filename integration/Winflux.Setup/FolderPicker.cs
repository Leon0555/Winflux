using System;
using System.Runtime.InteropServices;

namespace Winflux.Setup
{
    internal static class FolderPicker
    {
        [ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IFileDialog
        {
            [PreserveSig] int Show(IntPtr owner);
            void SetFileTypes(); void SetFileTypeIndex(); void GetFileTypeIndex(); void Advise(); void Unadvise();
            void SetOptions(uint flags);
            void GetOptions(out uint flags);
            void SetDefaultFolder(); void SetFolder(); void GetFolder(); void GetCurrentSelection();
            void SetFileName(); void GetFileName();
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
            void SetOkButtonLabel(); void SetFileNameLabel();
            void GetResult(out IShellItem item);
        }
        [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem
        {
            void BindToHandler(); void GetParent();
            void GetDisplayName(uint flags, [MarshalAs(UnmanagedType.LPWStr)] out string path);
        }
        internal static string Choose(IntPtr owner)
        {
            var dialog = (IFileDialog)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("dc1c5a9c-e88a-4dde-a5a1-60f82a20aef7"), true));
            IShellItem item = null;
            try
            {
                uint options;
                dialog.GetOptions(out options);
                // Pick an existing filesystem parent, without following shortcuts or changing the process directory.
                dialog.SetOptions(options | 0x20 | 0x40 | 0x8 | 0x800 | 0x100000 | 0x2000000);
                dialog.SetTitle("选择安装位置 · 将在所选目录中新建 Winflux 文件夹");
                int result = dialog.Show(owner);
                if (result == unchecked((int)0x800704C7)) return null;
                Marshal.ThrowExceptionForHR(result);
                dialog.GetResult(out item);
                string path;
                item.GetDisplayName(0x80058000, out path);
                return path;
            }
            finally
            {
                if (item != null) Marshal.ReleaseComObject(item);
                Marshal.ReleaseComObject(dialog);
            }
        }
    }
}
