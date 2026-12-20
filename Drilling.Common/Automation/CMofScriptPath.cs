namespace Drilling.Common.Automation;

public static class CMofScriptPath
{
    public const string ReviewFolder = "MOF_REVIEW";
    // Non-command first line. Review files retain their commands and line numbers
    // but must not be mistaken for controller input outside the application either.
    public const string UploadHoldMarker = "[UPLOAD_HOLD] :: DO NOT RUN";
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

        // The review header travels with a copied or renamed file.
        if (File.Exists(full))
        {
            using var reader = File.OpenText(full);
            CheckHeader(reader);
        }
    }

    public static bool IsHeld(string path)
    {
        using var reader = File.OpenText(path);
        return HasHoldMarker(reader);
    }

    public static void CheckHeader(TextReader reader)
    {
        if (HasHoldMarker(reader))
            throw new InvalidOperationException("검토용 스크립트는 장비로 전송하거나 실행할 수 없습니다.");
    }

    private static bool HasHoldMarker(TextReader reader)
    {
        while (reader.ReadLine() is { } line)
        {
            var text = line.AsSpan().TrimStart().TrimStart('\uFEFF').TrimStart();
            if (text.IsEmpty) continue;
            if (text.StartsWith(UploadHoldMarker, StringComparison.Ordinal)) return true;
            if (!text.StartsWith("//", StringComparison.Ordinal)) break;
        }
        return false;
    }
}
