using System;
using System.Collections.Generic;
using System.Linq;

namespace Wcc.App.ViewModels;

public static class UnitPreprocessorOptions
{
    public static bool IsDifficulty(string symbol, IEnumerable<string> declared) =>
        declared.Contains(symbol, StringComparer.Ordinal) || symbol is "EASY" or "NORMAL" or "HARD" or "NIGHTMARE";
}
