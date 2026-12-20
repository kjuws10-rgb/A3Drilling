namespace Drilling.Common.Automation;

public static class CMofScriptPath
{
    public const string ReviewFolder = "MOF_REVIEW";
    public const string PendingSuffix = ".building";

    // Applies to normal upload, buffered upload and local runs including raw commands.
    public static void RequireRunnable(string path)
    {
        var full = Path.GetFullPath(path.Trim());
        var parent = Path.GetFileName(Path.GetDirectoryName(full));
        if (full.EndsWith(PendingSuffix, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(parent, ReviewFolder, StringComparison.OrdinalIgnoreCase) ||
            parent?.StartsWith(ReviewFolder + "_", StringComparison.OrdinalIgnoreCase) == true)
            throw new InvalidOperationException("검토본 또는 생성 중인 파일은 업로드·실행할 수 없습니다.");
    }
}
