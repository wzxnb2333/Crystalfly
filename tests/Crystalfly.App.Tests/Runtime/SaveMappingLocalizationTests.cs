using Crystalfly.App.ViewModels;
using Crystalfly.Core.Configuration;
using Crystalfly.Core.Runtime;

namespace Crystalfly.App.Tests.Runtime;

public sealed class SaveMappingLocalizationTests
{
    [Theory]
    [InlineData(SaveMappingStage.Inspect, "读取映射", "inspecting the mapping")]
    [InlineData(SaveMappingStage.Create, "创建映射", "creating the mapping")]
    [InlineData(SaveMappingStage.VerifyNew, "验证新映射", "checking the new mapping")]
    [InlineData(SaveMappingStage.VerifyExisting, "验证已有映射", "checking the existing mapping")]
    public void Reports_stage_and_error_without_private_paths(SaveMappingStage stage, string chinese, string english)
    {
        var error = new SaveMappingBlockedException(stage,
            new IOException("private-path", unchecked((int)0x800701C0)));
        var loc = new LocalizationViewModel();
        foreach (var language in new[] { UiLanguage.SimplifiedChinese, UiLanguage.English })
        {
            loc.Apply(language);
            var message = loc.ErrorMessageFor(error);
            Assert.Contains(language == UiLanguage.English ? english : chinese, message);
            Assert.Contains("Win32 448", message);
            Assert.DoesNotContain("private-path", message);
        }
    }
}
