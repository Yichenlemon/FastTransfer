namespace FastTransfer.Models;

/// <summary>设备种类：可移动磁盘（盘符）、MTP 便携设备或 ADB 安卓设备。</summary>
public enum DeviceKind
{
    RemovableDrive,
    MtpDevice,
    AndroidAdb
}

/// <summary>单个文件复制状态。</summary>
public enum CopyStatus
{
    Pending,
    Copying,
    Done,
    Skipped,
    Failed
}

/// <summary>目标文件已存在时的处理策略。</summary>
public enum OverwriteMode
{
    Overwrite,
    Skip,
    Rename
}

/// <summary>复制完成后的校验方式。</summary>
public enum VerifyMode
{
    None,
    Size,
    Sha256
}

/// <summary>传输操作类型：复制或移动。</summary>
public enum OperationMode
{
    Copy,
    Move
}
