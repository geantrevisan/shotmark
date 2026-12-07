using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace ShotMark.UI
{
    /// <summary>Looks up the application's brushes and control themes (see the table at the top of App.axaml).</summary>
    public static class Res
    {
        /// <summary>A brush from App.axaml ("Fg", "Accent", "PanelBg"...); <paramref name="fallback"/> or white when missing.</summary>
        public static IBrush Brush(string key, IBrush? fallback = null) =>
            Find(key) as IBrush ?? fallback ?? Brushes.White;

        /// <summary>A control theme from App.axaml ("AccentButton", "FlatButton"...), to assign to a control's Theme.</summary>
        public static ControlTheme? Theme(string key) => Find(key) as ControlTheme;

        public static Color Color(string key, Color fallback = default) => Find(key) is Color c ? c : fallback;

        private static object? Find(string key)
        {
            var app = Application.Current;
            if (app == null) return null;
            return app.TryFindResource(key, app.ActualThemeVariant, out var value) ? value : null;
        }
    }
}
