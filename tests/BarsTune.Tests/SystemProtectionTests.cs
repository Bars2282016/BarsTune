using BarsTune.Services;

namespace BarsTune.Tests;

/// <summary>vssadmin может ответить кодом 0 и текстом «No items found»,
/// когда теневого хранилища нет. Это не должно выглядеть как включённая
/// защита системы.</summary>
public sealed class SystemProtectionTests
{
    [Theory]
    [InlineData("No items found that satisfy the query.", true)]
    [InlineData("Не найдено элементов, удовлетворяющих запросу.", true)]
    [InlineData("", true)]
    [InlineData("Used   Allocated   Maximum   % Used\r\n1.2 GB  1.2 GB  10 GB  12%", false)]
    [InlineData("vssadmin 1.1 - Volume Shadow Copy Service administrative command-line tool", false)]
    public void NoShadowStorageIsRecognized(string output, bool expected)
    {
        Assert.Equal(expected, SystemProtectionService.LooksLikeNoShadowStorage(output));
    }
}
