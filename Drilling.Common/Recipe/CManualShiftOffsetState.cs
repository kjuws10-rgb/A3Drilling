using System;
using System.Collections.Generic;
using System.Globalization;

namespace Drilling.Common.Recipe;

/// <summary>One frozen, logical Shift request in mm; Total is relative to the recipe origin.</summary>
public sealed record ST_MANUAL_SHIFT_OFFSET_RUN(
    Guid RunId,
    string RecipeId,
    bool IsRelative,
    double InputX,
    double InputY,
    double BaseX,
    double BaseY,
    double TotalX,
    double TotalY);

/// <summary>App-memory totals per recipe, with one pending machining request across all recipes.</summary>
public sealed class CManualShiftOffsetState
{
    public const string RunIdParameter = "MANUAL_SHIFT_RUN_ID";
    private readonly object _sync = new();
    private readonly Dictionary<string, (double X, double Y)> _totals = new(StringComparer.OrdinalIgnoreCase);
    private ST_MANUAL_SHIFT_OFFSET_RUN? _pending;

    public bool IsPending
    {
        get { lock (_sync) return _pending is not null; }
    }

    public (double X, double Y) GetTotal(string recipeId)
    {
        lock (_sync)
        {
            var key = NormalizeRecipeId(recipeId);
            return _totals.TryGetValue(key, out var total) ? total : (0.0, 0.0);
        }
    }

    /// <summary>Read-only preview of committed totals. It does not reserve or consume a run.</summary>
    public ST_MANUAL_SHIFT_OFFSET_RUN Preview(string recipeId, bool relative, double inputX, double inputY)
    {
        lock (_sync)
            return CreateRun(Guid.Empty, recipeId, relative, inputX, inputY);
    }

    public ST_MANUAL_SHIFT_OFFSET_RUN Begin(string recipeId, bool relative, double inputX, double inputY)
    {
        lock (_sync)
        {
            if (_pending is not null)
                throw new InvalidOperationException("A manual Shift request is already pending.");

            var run = CreateRun(Guid.NewGuid(), recipeId, relative, inputX, inputY);
            _pending = run;
            return run;
        }
    }

    /// <summary>Commit only after successful machining. A stale or altered request cannot commit.</summary>
    public bool Commit(ST_MANUAL_SHIFT_OFFSET_RUN run)
    {
        lock (_sync)
        {
            if (!MatchesPending(run)) return false;
            var accepted = _pending!;
            // Store the frozen, serialized total; adding Input again here would double-apply REL.
            _totals[accepted.RecipeId] = (accepted.TotalX, accepted.TotalY);
            _pending = null;
            return true;
        }
    }

    /// <summary>Release a cancelled/failed request without advancing its committed total.</summary>
    public bool Cancel(ST_MANUAL_SHIFT_OFFSET_RUN run)
    {
        lock (_sync)
        {
            if (!MatchesPending(run)) return false;
            _pending = null;
            return true;
        }
    }

    private ST_MANUAL_SHIFT_OFFSET_RUN CreateRun(Guid id, string recipeId, bool relative, double inputX, double inputY)
    {
        var key = NormalizeRecipeId(recipeId);
        if (!double.IsFinite(inputX)) throw new ArgumentOutOfRangeException(nameof(inputX), "Shift X must be finite.");
        if (!double.IsFinite(inputY)) throw new ArgumentOutOfRangeException(nameof(inputY), "Shift Y must be finite.");

        var basis = _totals.TryGetValue(key, out var total) ? total : (X: 0.0, Y: 0.0);
        var totalX = NormalizeTotal(relative ? basis.X + inputX : inputX);
        var totalY = NormalizeTotal(relative ? basis.Y + inputY : inputY);
        return new(id, key, relative, inputX, inputY, basis.X, basis.Y, totalX, totalY);
    }

    private static string NormalizeRecipeId(string recipeId)
    {
        var key = recipeId?.Trim();
        if (string.IsNullOrEmpty(key)) throw new ArgumentException("Recipe ID is required.", nameof(recipeId));
        return key;
    }

    private static double NormalizeTotal(double value)
    {
        if (!double.IsFinite(value)) throw new ArgumentOutOfRangeException(nameof(value), "Total Shift must be finite.");
        // Match the existing SHIFT_OFFSET_X/Y request serialization, rather than a different rounding rule.
        var text = value.ToString("0.000000", CultureInfo.InvariantCulture);
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var normalized) || !double.IsFinite(normalized))
            throw new ArgumentOutOfRangeException(nameof(value), "Serialized total Shift must be finite.");
        return normalized;
    }

    private bool MatchesPending(ST_MANUAL_SHIFT_OFFSET_RUN? run)
    {
        var expected = _pending;
        return expected is not null && run is not null && run.RunId != Guid.Empty
            && run.RunId == expected.RunId
            && string.Equals(run.RecipeId, expected.RecipeId, StringComparison.Ordinal)
            && run.IsRelative == expected.IsRelative
            && SameBits(run.InputX, expected.InputX) && SameBits(run.InputY, expected.InputY)
            && SameBits(run.BaseX, expected.BaseX) && SameBits(run.BaseY, expected.BaseY)
            && SameBits(run.TotalX, expected.TotalX) && SameBits(run.TotalY, expected.TotalY);
    }

    private static bool SameBits(double left, double right) => BitConverter.DoubleToInt64Bits(left) == BitConverter.DoubleToInt64Bits(right);
}
