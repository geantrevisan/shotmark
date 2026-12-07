using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using ShotMark.Core;
using ShotMark.Services;

namespace ShotMark.UI
{
    /// <summary>
    /// Renders the small Markdown subset used in release notes (headings, bullet/numbered lists,
    /// **bold**, `code`, [links](https://…)) as a read-only, theme-matching document.
    /// </summary>
    public static class MarkdownView
    {
        private static readonly Regex InlinePattern = new Regex(@"\*\*(.+?)\*\*|`([^`]+)`|\[([^\]]+)\]\((https?://[^)\s]+)\)", RegexOptions.Compiled);

        /// <summary>The document inside a vertical scroller, ready to be placed in a window.</summary>
        public static ScrollViewer Create(string markdown) => new ScrollViewer
        {
            Content = Render(markdown),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
        };

        /// <summary>The document itself (a vertical stack of paragraphs).</summary>
        public static StackPanel Render(string markdown)
        {
            var doc = new StackPanel { Margin = new Thickness(2, 0, 8, 8) };
            var fg = Res.Brush("Fg", Brushes.White);
            var accent = Res.Brush("Accent", Brushes.CornflowerBlue);

            Paragraph NewParagraph(Thickness margin) => new Paragraph
            {
                FontSize = 13.5,
                LineHeight = 20,
                Foreground = fg,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Left,
                Margin = margin,
            };

            bool inList = false;
            bool numbered = false;
            int number = 0;
            foreach (var raw in Regex.Replace(markdown ?? "", "<!--.*?-->", "", RegexOptions.Singleline).Replace("\r", "").Split('\n'))
            {
                string line = raw.TrimEnd();
                if (line.Trim().Length == 0)
                {
                    inList = false;
                    continue;
                }

                var heading = Regex.Match(line, @"^(#{1,6})\s+(.*)$");
                if (heading.Success)
                {
                    inList = false;
                    int level = heading.Groups[1].Value.Length;
                    var p = NewParagraph(new Thickness(0, doc.Children.Count == 0 ? 0 : level <= 2 ? 20 : 12, 0, 4));
                    p.FontWeight = FontWeight.SemiBold;
                    p.FontSize = level <= 2 ? 18 : level == 3 ? 14 : 13.5;
                    p.LineHeight = level <= 2 ? 26 : 20;
                    p.Foreground = level == 3 ? accent : fg;
                    AddInlines(p, heading.Groups[2].Value);
                    doc.Children.Add(p);
                    continue;
                }

                var bullet = Regex.Match(line, @"^\s*(?:([-*+])|(\d+)[.)])\s+(.*)$");
                if (bullet.Success)
                {
                    bool isNumbered = bullet.Groups[2].Success;
                    bool first = !inList || isNumbered != numbered;
                    if (first)
                    {
                        inList = true;
                        numbered = isNumbered;
                        number = 0;
                    }
                    number++;

                    var item = NewParagraph(new Thickness(0, 2, 0, 3));
                    AddInlines(item, bullet.Groups[3].Value);
                    var marker = new TextBlock
                    {
                        Text = isNumbered ? number + "." : "•",
                        FontSize = 13.5,
                        LineHeight = 20,
                        Foreground = fg,
                        Width = 20,
                        TextAlignment = isNumbered ? TextAlignment.Left : TextAlignment.Center,
                        Margin = new Thickness(0, 2, 0, 3),
                        VerticalAlignment = VerticalAlignment.Top,
                    };
                    var row = new DockPanel { Margin = new Thickness(0, first ? 2 : 0, 0, 0) };
                    DockPanel.SetDock(marker, Dock.Left);
                    row.Children.Add(marker);
                    row.Children.Add(item);
                    doc.Children.Add(row);
                    continue;
                }

                if (inList)
                {
                    // The list ended: leave the space a list has below it.
                    doc.Children.Add(new Border { Height = 6 });
                }
                inList = false;
                var para = NewParagraph(new Thickness(0, 4, 0, 4));
                AddInlines(para, line.Trim());
                doc.Children.Add(para);
            }
            return doc;
        }

        private static void AddInlines(Paragraph target, string text)
        {
            var inlines = target.Inlines!;
            int pos = 0;
            int length = 0; // characters added so far, to locate links for hit testing
            void Add(Inline inline, string content)
            {
                inlines.Add(inline);
                length += content.Length;
            }

            foreach (Match m in InlinePattern.Matches(text))
            {
                if (m.Index > pos)
                {
                    string plain = text.Substring(pos, m.Index - pos);
                    Add(new Run(plain), plain);
                }
                if (m.Groups[1].Success)
                {
                    Add(new Run(m.Groups[1].Value) { FontWeight = FontWeight.Bold }, m.Groups[1].Value);
                }
                else if (m.Groups[2].Success)
                {
                    Add(new Run(m.Groups[2].Value)
                    {
                        FontFamily = Fonts.Monospace,
                        FontSize = 12.5,
                        Background = Res.Brush("ControlBg", Brushes.DimGray),
                    }, m.Groups[2].Value);
                }
                else
                {
                    string caption = m.Groups[3].Value;
                    target.Links.Add((length, length + caption.Length, m.Groups[4].Value));
                    Add(new Run(caption)
                    {
                        Foreground = Res.Brush("Accent", Brushes.CornflowerBlue),
                        TextDecorations = TextDecorations.Underline,
                    }, caption);
                }
                pos = m.Index + m.Length;
            }
            if (pos < text.Length)
            {
                string rest = text.Substring(pos);
                Add(new Run(rest), rest);
            }
        }

        /// <summary>A text block whose link runs can be clicked.</summary>
        private sealed class Paragraph : TextBlock
        {
            public List<(int Start, int End, string Url)> Links { get; } = new List<(int, int, string)>();

            protected override Type StyleKeyOverride => typeof(TextBlock);

            private string? LinkAt(Point p)
            {
                if (Links.Count == 0) return null;
                var hit = TextLayout.HitTestPoint(new Point(p.X - Padding.Left, p.Y - Padding.Top));
                if (!hit.IsInside) return null;
                foreach (var (start, end, url) in Links)
                {
                    if (hit.TextPosition >= start && hit.TextPosition < end) return url;
                }
                return null;
            }

            protected override void OnPointerMoved(PointerEventArgs e)
            {
                base.OnPointerMoved(e);
                if (Links.Count == 0) return;
                Cursor = LinkAt(e.GetPosition(this)) != null ? new Cursor(StandardCursorType.Hand) : Cursor.Default;
            }

            protected override void OnPointerReleased(PointerReleasedEventArgs e)
            {
                base.OnPointerReleased(e);
                if (e.InitialPressMouseButton != MouseButton.Left) return;
                if (LinkAt(e.GetPosition(this)) is string url)
                {
                    Shell.OpenUrl(url);
                    e.Handled = true;
                }
            }
        }
    }
}
