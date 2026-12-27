using System;
using HostAgent.GuidedRecommendations;

namespace HostAgent.Desktop;

public partial class MainWindow
{
    private GuidedRecommendationsWindow? _guidedRecommendationsWindow;

    private void OpenGuidedRecommendations()
    {
        if (_guidedRecommendationsWindow is { IsVisible: true } existing)
        {
            existing.Activate();
            return;
        }

        var language = Localization.Culture.TwoLetterISOLanguageName switch
        {
            "cs" => GuidedLanguage.Czech,
            "de" => GuidedLanguage.German,
            _ => GuidedLanguage.English
        };
        var window = new GuidedRecommendationsWindow(language) { Owner = this };
        _guidedRecommendationsWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_guidedRecommendationsWindow, window))
                _guidedRecommendationsWindow = null;
        };
        window.Show();
    }
}
