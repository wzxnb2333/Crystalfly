using System.Reflection;
using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using Crystalfly.App.ViewModels;
using Crystalfly.Core.Configuration;

namespace Crystalfly.App.Tests.ViewModels;

public sealed class LocalizationViewModelTests
{

    [Fact]
    public void English_and_chinese_dictionaries_have_matching_keys_and_placeholders()
    {
        var type = typeof(LocalizationViewModel);
        var english = (IReadOnlyDictionary<string, string>)type
            .GetField("English", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;
        var chinese = (IReadOnlyDictionary<string, string>)type
            .GetField("Chinese", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;

        Assert.Equal(english.Keys.OrderBy(value => value), chinese.Keys.OrderBy(value => value));
        Assert.All(english, pair =>
        {
            Assert.False(string.IsNullOrWhiteSpace(pair.Value), pair.Key);
            Assert.False(string.IsNullOrWhiteSpace(chinese[pair.Key]), pair.Key);
            Assert.Equal(Placeholders(pair.Value), Placeholders(chinese[pair.Key]));
        });
    }

    private static IReadOnlyList<string> Placeholders(string value) =>
        Regex.Matches(value, @"\{\d+(?:[^}]*)\}")
            .Select(match => match.Value)
            .OrderBy(value => value)
            .ToArray();

    [Fact]
    public void Error_catalog_translates_every_message_and_preserves_technical_arguments()
    {
        var localization = new LocalizationViewModel();
        using var stream = typeof(LocalizationViewModel).Assembly.GetManifestResourceStream(
            "Crystalfly.Localization.errors.zh-CN.json")!;
        using var document = JsonDocument.Parse(stream);
        foreach (var entry in document.RootElement.EnumerateObject())
        {
            var text = entry.Value.GetProperty("Text").GetString()!;
            Assert.Equal(Placeholders(entry.Name), Placeholders(text));
            var placeholders = Regex.Matches(entry.Name, @"\{(\d+)\}")
                .Select(match => int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)).ToArray();
            var details = entry.Value.TryGetProperty("Details", out var detailElement)
                ? detailElement.EnumerateArray().Select(element => element.GetInt32()).ToArray()
                : [];
            var arguments = Enumerable.Range(0, placeholders.DefaultIfEmpty(-1).Max() + 1)
                .Select(index => details.Contains(index) ? "network failed" : $"__arg{index}__")
                .Cast<object>().ToArray();
            var translatedArguments = arguments.Select(argument => argument.Equals("network failed")
                ? (object)"网络请求失败。" : argument).ToArray();
            var source = string.Format(CultureInfo.InvariantCulture, entry.Name, arguments);
            var expected = string.Format(CultureInfo.InvariantCulture, text, translatedArguments);
            Assert.True(expected == localization.ErrorTextFor(source),
                $"{entry.Name}\nExpected {expected}\nActual {localization.ErrorTextFor(source)}");
        }
    }

    [Theory]
    [InlineData("network failed", "网络请求失败。")]
    [InlineData("bad password", "密码错误。")]
    public void Known_error_messages_are_chinese(string source, string expected)
    {
        var localization = new LocalizationViewModel();
        Assert.Equal(expected, localization.ErrorTextFor(source));
    }

    [Fact]
    public void System_errors_translate_the_cause_and_keep_paths_status_and_error_codes()
    {
        var localization = new LocalizationViewModel();
        var path = @"D:\Games\Hollow Knight\user1.dat";
        var missing = localization.ErrorMessageFor(new FileNotFoundException("Unexpected missing file", path));
        Assert.Contains("文件不存在", missing);
        Assert.Contains(path, missing);
        Assert.Contains("0x80070002", missing);
        var denied = localization.ErrorMessageFor(new Win32Exception(5, "Unrecognized system message"));
        Assert.Contains("拒绝访问", denied);
        var network = localization.ErrorMessageFor(new HttpRequestException("remote failure", null, HttpStatusCode.TooManyRequests));
        Assert.Contains("429", network);
        Assert.Contains("请求过于频繁", network);
        var dns = localization.ErrorMessageFor(new SocketException((int)SocketError.HostNotFound));
        Assert.Contains("服务器地址", dns);
        var nested = localization.ErrorMessageFor(new InvalidOperationException("Unexpected failure",
            new IOException("Unexpected disk failure", unchecked((int)0x80070070))));
        Assert.Contains("磁盘空间不足", nested);
        Assert.Contains("0x80070070", nested);
        Assert.DoesNotContain("Unexpected", nested);
        Assert.Equal(path, localization.ErrorDetailFor(path));
        var chinesePath = @"D:\游戏\user1.dat";
        var unknown = localization.ErrorMessageFor(new IOException($"Unexpected failure at '{chinesePath}'"));
        Assert.Contains(chinesePath, unknown);
        Assert.DoesNotContain("Unexpected", unknown);
        var tls = localization.ErrorMessageFor(new HttpRequestException(
            "The SSL connection could not be established, see inner exception.", new IOException("network failed")));
        Assert.Contains("安全连接", tls);
        Assert.Contains("网络请求失败", tls);
    }

    [Fact]
    public void English_errors_and_chinese_messages_keep_their_existing_language()
    {
        var localization = new LocalizationViewModel();
        Assert.Equal("游戏仍在运行，请稍后重试。", localization.ErrorMessageFor(new IOException("游戏仍在运行，请稍后重试。")));
        localization.Apply(UiLanguage.English);
        Assert.Equal("network failed", localization.ErrorTextFor("network failed"));
        Assert.Contains("network failed", localization.ErrorMessageFor(new InvalidOperationException("network failed")));
    }
}
