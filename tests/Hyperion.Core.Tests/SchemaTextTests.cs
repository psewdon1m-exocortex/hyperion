using System.Reflection;
using Hyperion.Core;
using Xunit;

namespace Hyperion.Core.Tests;

public sealed class SchemaTextTests
{
    private static string Prior(string text) => string.Concat(text.Where(c => !char.IsWhiteSpace(c))).TrimEnd(';');
    private static void EquivalentToPrior(string left, string right)
        => Assert.Equal(Prior(left) == Prior(right), SchemaText.Equivalent(left, right));

    [Theory]
    [InlineData("", " ;\t;\r\n")]
    [InlineData("CREATE TABLE t(x)", " CREATE\tTABLE t(x); ;\n")]
    [InlineData("a;b", "ab")]
    [InlineData("a;;b;", "a;b;")]
    [InlineData("A", "a")]
    [InlineData("CREATE TABLE t(x)", "CREATE TABLE t(x) /*unknown*/")]
    [InlineData("a\0b;", "a\0b")]
    [InlineData("a\u200bb", "ab")]
    [InlineData("x' ; '", "x';'")]
    public void BoundaryCasesRetainHistoricalSemantics(string left, string right)
        => EquivalentToPrior(left, right);

    [Fact]
    public void EveryUtf16CharacterRetainsHistoricalWhitespaceAndLiteralSemantics()
    {
        for (var n = 0; n <= char.MaxValue; n++)
        {
            var character = (char)n;
            EquivalentToPrior("A" + character + "B;", "AB");
            EquivalentToPrior("A;" + character + ";", "A");
            EquivalentToPrior("A" + character, "A" + character);
        }
    }

    [Fact]
    public void ActualModuleDefinitionsAndAdversarialMutationsMatchOriginalOracle()
    {
        var texts = typeof(HyperionStateStore).GetFields(BindingFlags.Static | BindingFlags.NonPublic)
            .Where(field => field.Name.Contains("Schema", StringComparison.Ordinal) || field.Name.Contains("Fence", StringComparison.Ordinal))
            .SelectMany(field => field.GetValue(null) switch
            {
                Dictionary<string, string> definitions => definitions.Values,
                string text => new[] { text },
                _ => Enumerable.Empty<string>()
            }).Distinct(StringComparer.Ordinal).ToArray();
        Assert.True(texts.Length > 50);
        foreach (var original in texts)
        {
            EquivalentToPrior(original, original);
            EquivalentToPrior(original, " \t" + original + "; \r\n;\u2003");
            EquivalentToPrior(original, original.Replace(" ", "\u2003\t", StringComparison.Ordinal));
            EquivalentToPrior(original, original + " /*unrecognized-layout*/");
            EquivalentToPrior(original, original.ToLowerInvariant());
            EquivalentToPrior(original, original[..^1]);
            EquivalentToPrior(original, original + " extra");
        }
        var random = new Random(74815);
        const string alphabet = "aAbB()'\";/*x*/\0 \t\r\n\u00a0\u2003\u200b";
        for (var n = 0; n < 4000; n++)
        {
            var left = new string(Enumerable.Range(0, random.Next(128)).Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray());
            var right = n % 2 == 0 ? left + " ; \t;" : new string(Enumerable.Range(0, random.Next(128)).Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray());
            EquivalentToPrior(left, right);
        }
    }
}
