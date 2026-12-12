using System.Collections.Frozen;
using System.ComponentModel;
using System.Globalization;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Crystalfly.Localization;

internal static class ErrorTextLocalizer
{
    private sealed record Translation(string Text, int[]? Details);
    private sealed record Template(Regex Pattern, Translation Translation, int[] Arguments);
    private sealed record Catalog(FrozenDictionary<string, Translation> Exact, Template[] Templates);

    private static readonly Regex Placeholder = new(@"\{(\d+)\}", RegexOptions.CultureInvariant);
    private static readonly Regex TechnicalIdentifiers = new(
        "(?:[A-Za-z]:[\\\\/][^\\r\\n\"'<>|]*|https?://[^\\s\"'<>]+|\\b(?:0x[0-9a-fA-F]+|HTTP\\s+\\d{3})\\b)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(100));
    private static readonly Regex QuotedValues = new("'[^'\\r\\n]*'|\"[^\"\\r\\n]*\"",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(100));
    private static readonly Lazy<Catalog> Messages = new(LoadCatalog);

    public static string Translate(string message) => Translate(message, 0);

    public static string TranslateDetail(string message) =>
        TryTranslate(message, 0, out var translated) ? translated : message;

    private static string Translate(string message, int depth)
    {
        if (string.IsNullOrWhiteSpace(message)) return message;
        if (TryTranslate(message, depth, out var translated)) return translated;
        if (message.Contains('\n'))
            return string.Join(Environment.NewLine, message.Split('\n').Select(line => Translate(line.TrimEnd('\r'), depth)));
        if (HasChineseText(message)) return message;
        return WithIdentifiers("操作失败。", message);
    }

    public static string ForException(Exception exception)
    {
        if (exception is AggregateException aggregate)
            return string.Join(Environment.NewLine, aggregate.Flatten().InnerExceptions.Select(ForException).Distinct());
        if (exception is TargetInvocationException { InnerException: { } invoked }) return ForException(invoked);

        var message = exception.Message;
        if (exception is ArgumentException { ParamName: not null })
        {
            var suffix = message.LastIndexOf(" (Parameter '", StringComparison.Ordinal);
            if (suffix >= 0) message = message[..suffix];
        }
        if (TryTranslate(message, 0, out var translated))
        {
            if (exception.InnerException is { } cause && !message.Contains(cause.Message, StringComparison.Ordinal))
                translated += Environment.NewLine + ForException(cause);
            return translated;
        }

        var summary = exception switch
        {
            DirectoryNotFoundException => "目录不存在。",
            FileNotFoundException => "文件不存在。",
            UnauthorizedAccessException => "拒绝访问。",
            PathTooLongException => "路径过长。",
            SocketException socket => SocketErrorDescription(socket.SocketErrorCode),
            Win32Exception windows => WindowsError(windows.NativeErrorCode),
            HttpRequestException { StatusCode: { } status } => $"网络请求失败，HTTP 状态码 {(int)status}（{HttpStatus((int)status)}）。",
            HttpRequestException => "网络请求失败。",
            TimeoutException or TaskCanceledException => "操作超时或任务已取消。",
            OperationCanceledException => "操作已取消。",
            JsonException json => JsonError(json),
            InvalidDataException => "数据无效或格式损坏。",
            CryptographicException => "文件或签名校验失败。",
            IOException io => WindowsError(io.HResult & 0xffff),
            ArgumentException => "参数无效。",
            NotSupportedException => "不支持此操作。",
            InvalidOperationException => "当前状态无法执行此操作。",
            _ => "发生未预期的错误。"
        };
        if (HasChineseText(message)
            && exception is not Win32Exception and not JsonException) return message;
        var file = (exception as FileNotFoundException)?.FileName;
        var detail = file is not null ? $"{summary} {file}" : WithIdentifiers(summary, message);
        if (exception is ArgumentException argument && argument.ParamName is not null)
            detail += $"（参数 {argument.ParamName}）";
        if (exception.InnerException is { } inner) detail += Environment.NewLine + ForException(inner);
        return $"{detail}（错误码 0x{exception.HResult:X8}）";
    }

    private static string JsonError(JsonException exception) =>
        "JSON 数据格式无效。"
        + (exception.Path is { } path ? $"位置 {path}。" : "")
        + (exception.LineNumber is { } line ? $"第 {line + 1} 行。" : "")
        + (exception.BytePositionInLine is { } position ? $"字节位置 {position}。" : "");

    private static string WindowsError(int code) => code switch
    {
        2 => "文件不存在。", 3 => "目录不存在。", 5 => "拒绝访问。",
        32 or 33 => "文件正被其他进程占用。", 39 or 112 => "磁盘空间不足。",
        80 or 183 => "目标文件或目录已存在。", 123 => "文件名或路径无效。",
        206 => "路径过长。", 995 => "操作已取消。",
        _ => "文件或系统操作失败。"
    };

    private static string SocketErrorDescription(SocketError error) => error switch
    {
        SocketError.HostNotFound or SocketError.NoData => "无法解析服务器地址，请检查网络或 DNS 设置。",
        SocketError.ConnectionRefused => "服务器拒绝连接。",
        SocketError.ConnectionReset or SocketError.ConnectionAborted => "连接已中断。",
        SocketError.TimedOut => "网络连接超时。",
        SocketError.NetworkUnreachable or SocketError.HostUnreachable => "无法连接到目标网络或服务器。",
        _ => "网络连接失败。"
    };

    private static string HttpStatus(int status) => status switch
    {
        400 => "请求参数无效", 401 => "身份验证失败", 403 => "拒绝访问", 404 => "资源不存在",
        408 => "请求超时", 429 => "请求过于频繁", 500 => "服务器内部错误",
        502 => "网关错误", 503 => "服务暂时不可用", 504 => "网关超时",
        _ => "服务器返回错误"
    };

    private static string WithIdentifiers(string summary, string message)
    {
        var identifiers = TechnicalIdentifiers.Matches(message[..Math.Min(message.Length, 16384)]);
        var details = identifiers.Select(match => match.Value.TrimEnd('.', ',', ' ')).Distinct().ToArray();
        return details.Length == 0 ? summary : summary + " " + string.Join(" · ", details);
    }

    private static bool HasChineseText(string message)
    {
        var prose = QuotedValues.Replace(TechnicalIdentifiers.Replace(message[..Math.Min(message.Length, 16384)], ""), "");
        return prose.Any(character => character is >= '\u3400' and <= '\u9fff');
    }

    private static bool TryTranslate(string message, int depth, out string translated)
    {
        translated = message;
        if (depth > 8 || message.Length > 16384) return false;
        var catalog = Messages.Value;
        if (catalog.Exact.TryGetValue(message.Trim(), out var exact))
        {
            translated = exact.Text;
            return true;
        }
        foreach (var template in catalog.Templates)
        {
            var match = template.Pattern.Match(message.Trim());
            if (!match.Success) continue;
            var arguments = new object[template.Arguments.Max() + 1];
            foreach (var index in template.Arguments)
            {
                var value = match.Groups[$"a{index}"].Value;
                arguments[index] = template.Translation.Details?.Contains(index) == true
                    ? Translate(value, depth + 1)
                    : TryTranslate(value, depth + 1, out var nested) ? nested : value;
            }
            translated = string.Format(CultureInfo.InvariantCulture, template.Translation.Text, arguments);
            return true;
        }
        return false;
    }

    private static Catalog LoadCatalog()
    {
        using var stream = typeof(ErrorTextLocalizer).Assembly.GetManifestResourceStream("Crystalfly.Localization.errors.zh-CN.json")
            ?? throw new InvalidOperationException("Missing error translations.");
        var entries = JsonSerializer.Deserialize<Dictionary<string, Translation>>(stream)!;
        var exact = new Dictionary<string, Translation>(StringComparer.OrdinalIgnoreCase);
        var templates = new List<Template>();
        foreach (var (source, translation) in entries.OrderByDescending(entry => Placeholder.Replace(entry.Key, "").Length))
        {
            var normalizedSource = source.Trim();
            var placeholders = Placeholder.Matches(normalizedSource);
            if (placeholders.Count == 0)
            {
                exact[source.Trim()] = translation;
                continue;
            }
            var pattern = new StringBuilder("\\A");
            var position = 0;
            var arguments = new List<int>();
            foreach (Match placeholder in placeholders)
            {
                var index = int.Parse(placeholder.Groups[1].Value, CultureInfo.InvariantCulture);
                pattern.Append(Regex.Escape(normalizedSource[position..placeholder.Index]));
                pattern.Append($"(?<a{index}>.*?)");
                arguments.Add(index);
                position = placeholder.Index + placeholder.Length;
            }
            pattern.Append(Regex.Escape(normalizedSource[position..])).Append("\\z");
            templates.Add(new(new Regex(pattern.ToString(), RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.NonBacktracking,
                TimeSpan.FromMilliseconds(100)), translation, arguments.ToArray()));
        }
        return new(exact.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase), templates.ToArray());
    }
}
