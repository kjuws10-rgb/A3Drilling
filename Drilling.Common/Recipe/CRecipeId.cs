namespace Drilling.Common.Recipe;

public static class CRecipeId
{
    // Inputs can be IDs or CSV paths. The dot in a recipe ID (e.g. trial.2) is part of its name.
    public static string FromName(string? value)
    {
        var name = Path.GetFileName(value?.Trim() ?? "");
        return name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }
}
