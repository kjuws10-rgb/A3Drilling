using System.Text.Json;
using Drilling.Common.Correction;

namespace Drilling.File.JHMI;

public sealed partial class CSettingFile : IWapageBaseStore
{
    private string WapageBasePath(ST_WAPAGE_BASE_CONTEXT context)
    {
        if (string.IsNullOrWhiteSpace(context.RecipeId) || context.RecipeId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("Wapage Base 레시피 이름을 확인하세요.");
        return Path.Combine(_settingDirectory, "WapageBase", context.IsSimulation ? "SIM" : "REAL",
            $"Base_{context.RecipeId}.json");
    }

    ST_WAPAGE_BASE_SNAPSHOT? IWapageBaseStore.ReadBase(ST_WAPAGE_BASE_CONTEXT context)
    {
        try
        {
            using var stream = System.IO.File.OpenRead(WapageBasePath(context));
            return JsonSerializer.Deserialize<ST_WAPAGE_BASE_SNAPSHOT>(stream)
                ?? throw new InvalidDataException("Wapage Base 저장값이 없습니다.");
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    void IWapageBaseStore.SaveBase(ST_WAPAGE_BASE_SNAPSHOT snapshot)
    {
        var path = WapageBasePath(snapshot.Context);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = System.IO.File.Create(temp))
                JsonSerializer.Serialize(stream, snapshot);
            System.IO.File.Move(temp, path, overwrite: true);
        }
        finally { System.IO.File.Delete(temp); }
    }
}
