using System.Windows;
using System.Windows.Media;
using PdfReader.Core.Translation;

namespace PdfReader.App.Views;

public partial class SettingsWindow : Window
{
    private readonly AppSettings _settings;
    private readonly DeepSeekTranslator _translator;
    private bool _keyVisible;

    public SettingsWindow(AppSettings settings, DeepSeekTranslator translator)
    {
        InitializeComponent();
        _settings = settings;
        _translator = translator;

        ApiKeyPasswordBox.Password = settings.DeepSeekApiKey;
        ApiKeyTextBox.Text = settings.DeepSeekApiKey;
        BaseUrlTextBox.Text = settings.DeepSeekBaseUrl;
        ModelComboBox.Text = settings.DeepSeekModel;
        TargetLanguageComboBox.Text = settings.TargetLanguage;
        AutoTranslateCheckBox.IsChecked = settings.AutoTranslateOnSelect;
    }

    private string CurrentApiKey => _keyVisible ? ApiKeyTextBox.Text : ApiKeyPasswordBox.Password;

    private void ToggleKeyButton_Click(object sender, RoutedEventArgs e)
    {
        if (_keyVisible)
        {
            ApiKeyPasswordBox.Password = ApiKeyTextBox.Text;
            ApiKeyTextBox.Visibility = Visibility.Collapsed;
            ApiKeyPasswordBox.Visibility = Visibility.Visible;
            ToggleKeyButton.Content = "显示";
            _keyVisible = false;
        }
        else
        {
            ApiKeyTextBox.Text = ApiKeyPasswordBox.Password;
            ApiKeyPasswordBox.Visibility = Visibility.Collapsed;
            ApiKeyTextBox.Visibility = Visibility.Visible;
            ToggleKeyButton.Content = "隐藏";
            _keyVisible = true;
        }
    }

    private AppSettings BuildTempSettings() => new()
    {
        DeepSeekApiKey = CurrentApiKey.Trim(),
        DeepSeekBaseUrl = string.IsNullOrWhiteSpace(BaseUrlTextBox.Text) ? "https://api.deepseek.com" : BaseUrlTextBox.Text.Trim(),
        DeepSeekModel = string.IsNullOrWhiteSpace(ModelComboBox.Text) ? "deepseek-chat" : ModelComboBox.Text.Trim(),
        TargetLanguage = string.IsNullOrWhiteSpace(TargetLanguageComboBox.Text) ? "中文" : TargetLanguageComboBox.Text.Trim(),
        AutoTranslateOnSelect = AutoTranslateCheckBox.IsChecked == true
    };

    private async void TestButton_Click(object sender, RoutedEventArgs e)
    {
        TestButton.IsEnabled = false;
        TestStatusText.Foreground = new SolidColorBrush(Color.FromRgb(74, 82, 96));
        TestStatusText.Text = "正在测试 DeepSeek 连接...";

        try
        {
            var temp = BuildTempSettings();
            var result = await _translator.TestConnectionAsync(temp);
            var preview = result.Replace('\n', ' ');
            if (preview.Length > 48) preview = preview[..48] + "...";
            TestStatusText.Foreground = new SolidColorBrush(Color.FromRgb(22, 163, 74));
            TestStatusText.Text = $"连接成功：{preview}";
        }
        catch (Exception ex)
        {
            TestStatusText.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38));
            TestStatusText.Text = ex.Message;
        }
        finally
        {
            TestButton.IsEnabled = true;
        }
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var updated = BuildTempSettings();
        _settings.DeepSeekApiKey = updated.DeepSeekApiKey;
        _settings.DeepSeekBaseUrl = updated.DeepSeekBaseUrl;
        _settings.DeepSeekModel = updated.DeepSeekModel;
        _settings.TargetLanguage = updated.TargetLanguage;
        _settings.AutoTranslateOnSelect = updated.AutoTranslateOnSelect;
        DialogResult = true;
        Close();
    }
}
