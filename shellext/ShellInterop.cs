using System.Runtime.InteropServices;

namespace PengchuanShellExt;

/// <summary>
/// Windows 外壳 COM 接口的托管声明（只声明本扩展真正用到的部分）。
///
/// 为什么手写而不是引用 Windows SDK 互操作程序集：
/// 本机没有 Windows SDK / C++ 工具链，为此仅需约 5 个接口。
/// 手写声明可避免引入 <c>Microsoft.Windows.SDK.NET</c> 这类大依赖，
/// 也不会把整个 WinRT 投影带进 explorer.exe 进程（越小越稳）。
/// 所有 GUID / 方法顺序必须与 shobjidl_core.h 完全一致，错一个都会导致
/// 资源管理器调用时崩溃或菜单不显示。
/// </summary>
internal static class ShellGuids
{
    /// <summary>IExplorerCommand 的接口 IID（a08ce4d0-fa25-44ab-b57c-c7b1c323e0b9）</summary>
    public static readonly Guid IID_IExplorerCommand =
        new("a08ce4d0-fa25-44ab-b57c-c7b1c323e0b9");

    /// <summary>IShellItemArray 的接口 IID（b63ea76d-1f85-456f-a19c-48159efa858b）</summary>
    public static readonly Guid IID_IShellItemArray =
        new("b63ea76d-1f85-456f-a19c-48159efa858b");

    /// <summary>IEnumShellItems 的接口 IID（70629033-e363-4a28-a567-0db78006e6d7）</summary>
    public static readonly Guid IID_IEnumShellItems =
        new("70629033-e363-4a28-a567-0db78006e6d7");
}

/// <summary>EXPCMDSTATE：菜单项状态</summary>
public enum ECommandState : uint
{
    /// <summary>启用（可点击）</summary>
    Enabled = 0x00000000,
    /// <summary>隐藏</summary>
    Hidden = 0x00000001,
    /// <summary>禁用（灰显）</summary>
    Disabled = 0x00000002,
    /// <summary>未勾选</summary>
    Unchecked = 0x00000004,
    /// <summary>已勾选</summary>
    Checked = 0x00000008,
    /// <summary>灰显但仍可展开子菜单</summary>
    DisabledButHasSubcommands = 0x00000010
}

/// <summary>EXPCMDFLAGS：菜单项标志</summary>
[Flags]
public enum ECommandFlags : uint
{
    Default = 0x00000000,
    HasSubCommands = 0x00000001,
    HasSplitButton = 0x00000002,
    HideLabel = 0x00000004,
    IsSeparator = 0x00000008,
    HasLuaShield = 0x00000010,
    SeparatorBefore = 0x00000020,
    SeparatorAfter = 0x00000040,
    IsDropDown = 0x00000080,
    Toggleable = 0x00000100,
    AutoMenuIcons = 0x00000200
}

/// <summary>SIGDN：取显示名的方式</summary>
public enum Sigdn : uint
{
    /// <summary>文件系统路径（我们需要的）</summary>
    FileSysPath = 0x80058000
}

/// <summary>
/// IShellItem（shobjidl_core.h）。
/// 只用到 GetDisplayName，其余方法按 vtable 顺序占位，**顺序不可改动**。
/// </summary>
[ComImport]
[Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IShellItem
{
    void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);

    void GetParent(out IShellItem ppsi);

    [PreserveSig]
    int GetDisplayName(Sigdn sigdnName, out IntPtr ppszName);

    void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);

    void Compare(IShellItem psi, uint hint, out int piOrder);
}

/// <summary>
/// IEnumShellItems（shobjidl_core.h）。
/// 用于遍历用户选中的全部文件（支持多选批量发送）。
/// </summary>
[ComImport]
[Guid("70629033-e363-4a28-a567-0db78006e6d7")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IEnumShellItems
{
    [PreserveSig]
    int Next(uint celt, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IShellItem[] rgelt,
             out uint pceltFetched);

    [PreserveSig]
    int Skip(uint celt);

    [PreserveSig]
    int Reset();

    [PreserveSig]
    int Clone(out IEnumShellItems ppenum);
}

/// <summary>
/// IShellItemArray（shobjidl_core.h）。
/// 资源管理器把当前选中项打包成这个接口传给 IExplorerCommand。
/// </summary>
[ComImport]
[Guid("b63ea76d-1f85-456f-a19c-48159efa858b")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IShellItemArray
{
    void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppvOut);

    void GetPropertyStore(uint flags, ref Guid riid, out IntPtr ppv);

    void GetPropertyDescriptionList(IntPtr keyType, ref Guid riid, out IntPtr ppv);

    void GetAttributes(uint attribFlags, uint sfgaoMask, out uint psfgaoAttribs);

    void GetCount(out uint pdwNumItems);

    void GetItemAt(uint dwIndex, out IShellItem ppsi);

    void EnumItems(out IEnumShellItems ppenumShellItems);
}

/// <summary>
/// IExplorerCommand（shobjidl_core.h）。
///
/// **方法顺序与签名必须与原生头文件完全一致**：COM 是按 vtable 槽位调用的，
/// 少一个方法或多一个参数都会让资源管理器跳到错误地址（表现为右键无响应或 explorer.exe 崩溃）。
/// 顺序：GetTitle, GetIcon, GetToolTip, GetCanonicalName, GetState,
///       Invoke, GetFlags, EnumSubCommands。
/// </summary>
[ComImport]
[Guid("a08ce4d0-fa25-44ab-b57c-c7b1c323e0b9")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IExplorerCommand
{
    [PreserveSig]
    int GetTitle(IShellItemArray? psiItemArray, out IntPtr ppszName);

    [PreserveSig]
    int GetIcon(IShellItemArray? psiItemArray, out IntPtr ppszIcon);

    [PreserveSig]
    int GetToolTip(IShellItemArray? psiItemArray, out IntPtr ppszInfotip);

    [PreserveSig]
    int GetCanonicalName(IShellItemArray? psiItemArray, out Guid pguidCommandName);

    [PreserveSig]
    int GetState(IShellItemArray? psiItemArray, [MarshalAs(UnmanagedType.Bool)] bool fOkToBeSlow,
                 out ECommandState pCmdState);

    [PreserveSig]
    int Invoke(IShellItemArray? psiItemArray, IntPtr pbc);

    [PreserveSig]
    int GetFlags(out ECommandFlags pFlags);

    [PreserveSig]
    int EnumSubCommands(out IntPtr ppEnum);
}
