namespace PdfReader.Core.Translation;

public sealed class AppSettings
{
    public string DeepSeekApiKey { get; set; } = string.Empty;
    public string DeepSeekBaseUrl { get; set; } = "https://api.deepseek.com";
    public string DeepSeekModel { get; set; } = "deepseek-chat";
    public string TargetLanguage { get; set; } = "中文";
    public bool AutoTranslateOnSelect { get; set; }
    public string LastHighlightColor { get; set; } = "#FFE066";
    public string LastPenColor { get; set; } = "#E53935";
    public float LastPenWidthPt { get; set; } = 2.0f;
    public List<string> RecentFiles { get; set; } = [];

    public string GetEffectiveApiKey()
    {
        if (!string.IsNullOrWhiteSpace(DeepSeekApiKey))
            return DeepSeekApiKey.Trim();
        return Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY")?.Trim() ?? string.Empty;
    }

    public void AddRecentFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        RecentFiles.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        RecentFiles.Insert(0, path);
        if (RecentFiles.Count > 15)
            RecentFiles.RemoveRange(15, RecentFiles.Count - 15);
    }
}
