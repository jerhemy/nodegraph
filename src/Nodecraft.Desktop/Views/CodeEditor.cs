using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using AvaloniaEdit;
using AvaloniaEdit.CodeCompletion;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Indentation.CSharp;
using AvaloniaEdit.Rendering;
using AvaloniaEdit.TextMate;
using Nodecraft.Runtime.Plugins;
using TextMateSharp.Grammars;

namespace Nodecraft.Desktop.Views;

/// <summary>
/// A C# code editor: syntax colouring (light and dark), line numbers, C# auto-indent, undo, search (Ctrl+F), and,
/// when it's given a language service, squiggles under errors and warnings, hover info and completion (as you type,
/// or Ctrl+Space).
/// </summary>
public sealed class CodeEditor : Border
{
    private static readonly FontFamily Mono = new("Cascadia Code, Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, monospace");
    private static readonly RegistryOptions Grammars = new(ThemeName.LightPlus);

    private readonly TextEditor _editor;
    private readonly TextMate.Installation _textMate;
    private readonly Squiggles _squiggles;
    private CompletionWindow? _completion;
    private CancellationTokenSource? _completionRequest;
    private CancellationTokenSource? _hoverRequest;

    public CodeEditor()
    {
        Classes.Add("code-editor");
        _editor = new TextEditor
        {
            FontFamily = Mono,
            FontSize = 12.5,
            ShowLineNumbers = true,
            WordWrap = false,
            Padding = new Thickness(4, 6, 6, 6),
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
        };
        _editor.Options.ConvertTabsToSpaces = true;
        _editor.Options.IndentationSize = 4;
        _editor.Options.EnableHyperlinks = false;
        _editor.Options.EnableEmailHyperlinks = false;
        _editor.Options.HighlightCurrentLine = true;
        _editor.TextArea.IndentationStrategy = new CSharpIndentationStrategy(_editor.Options);
        _editor.TextArea.TextView.Margin = new Thickness(8, 0, 0, 0);

        _textMate = _editor.InstallTextMate(Grammars);
        _textMate.SetGrammar(Grammars.GetScopeByLanguageId("csharp"));
        ApplyTheme();
        ActualThemeVariantChanged += (_, _) => ApplyTheme();

        _squiggles = new Squiggles(_editor.Document, this);
        _editor.TextArea.TextView.BackgroundRenderers.Add(_squiggles);
        _editor.DocumentChanged += (_, _) => _squiggles.Attach(_editor.Document);

        Child = _editor;

        _editor.TextChanged += (_, _) => TextChanged?.Invoke();
        _editor.TextArea.TextEntering += OnTextEntering;
        _editor.TextArea.TextEntered += OnTextEntered;
        _editor.AddHandler(KeyDownEvent, OnKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        _editor.PointerHover += OnPointerHover;
        _editor.PointerHoverStopped += (_, _) => HideHover();
        _editor.PointerExited += (_, _) => HideHover();
    }

    public event Action? TextChanged;

    public string Text
    {
        get => _editor.Text;
        set
        {
            if (_editor.Text != value)
            {
                _editor.Document.Text = value;
            }
        }
    }

    public bool IsReadOnly
    {
        get => _editor.IsReadOnly;
        set => _editor.IsReadOnly = value;
    }

    /// <summary>Completions for the text at an offset; called off the UI thread.</summary>
    public Func<string, int, CancellationToken, Task<CodeCompletions?>>? CompletionProvider { get; set; }

    /// <summary>What's at an offset (signature and docs); called off the UI thread.</summary>
    public Func<string, int, CancellationToken, Task<CodeHover?>>? HoverProvider { get; set; }

    /// <summary>The problems the squiggles show; <paramref name="forText"/> is the text they were found in.</summary>
    public void SetDiagnostics(IReadOnlyList<CodeDiagnostic> diagnostics, string forText)
    {
        if (forText == Text)
        {
            _squiggles.Set(diagnostics);
            _editor.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);
        }
    }

    /// <summary>Puts the caret at a 1-based line and column, scrolls to it and focuses the editor.</summary>
    public void GoTo(int line, int column = 1)
    {
        var document = _editor.Document;
        var target = document.GetLineByNumber(Math.Clamp(line, 1, document.LineCount));
        _editor.CaretOffset = target.Offset + Math.Clamp(column - 1, 0, target.Length);
        _editor.TextArea.ClearSelection();
        _editor.ScrollTo(target.LineNumber, column);
        _editor.TextArea.Focus();
    }

    public void FocusEditor() => _editor.TextArea.Focus();

    private void ApplyTheme()
    {
        var dark = ActualThemeVariant == ThemeVariant.Dark;
        _textMate.SetTheme(Grammars.LoadTheme(dark ? ThemeName.DarkPlus : ThemeName.LightPlus));
        _editor.TextArea.TextView.CurrentLineBackground = new SolidColorBrush(dark ? Color.FromArgb(18, 255, 255, 255) : Color.FromArgb(10, 0, 0, 40));
        _editor.TextArea.TextView.CurrentLineBorder = null;
        _editor.TextArea.CaretBrush = new SolidColorBrush(dark ? Color.FromRgb(0xe6, 0xe7, 0xee) : Color.FromRgb(0x1d, 0x1f, 0x27));
        _editor.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            e.Handled = true;
            _ = ShowCompletionsAsync();
        }
        else if (e.Key == Key.Escape)
        {
            HideHover();
        }
    }

    /// <summary>'.', '(' and the like accept the selected completion before they're typed; other punctuation closes the list.</summary>
    private void OnTextEntering(object? sender, TextInputEventArgs e)
    {
        if (_completion is null || string.IsNullOrEmpty(e.Text) || IsIdentifierChar(e.Text[0]))
        {
            return;
        }

        var typed = _editor.CaretOffset - _completion.StartOffset;
        if (".([;,<".Contains(e.Text[0]) && typed > 0 && _completion.CompletionList.SelectedItem is not null)
        {
            _completion.CompletionList.RequestInsertion(e);
        }
        else
        {
            _completion.Close();
        }
    }

    /// <summary>Opens the list after '.' and when a word starts.</summary>
    private void OnTextEntered(object? sender, TextInputEventArgs e)
    {
        if (_completion is not null || string.IsNullOrEmpty(e.Text) || CompletionProvider is null)
        {
            return;
        }

        var c = e.Text[^1];
        var caret = _editor.CaretOffset;
        var startsWord = (char.IsLetter(c) || c == '_') && (caret < 2 || !IsIdentifierChar(_editor.Document.GetCharAt(caret - 2)));
        if ((c == '.' || startsWord) && !InCommentOrString(caret))
        {
            _ = ShowCompletionsAsync();
        }
    }

    private async Task ShowCompletionsAsync()
    {
        if (CompletionProvider is not { } provider)
        {
            return;
        }

        _completionRequest?.Cancel();
        var request = _completionRequest = new CancellationTokenSource();
        var text = Text;
        var caret = _editor.CaretOffset;
        CodeCompletions? completions;
        try
        {
            completions = await Task.Run(() => provider(text, caret, request.Token), request.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        // Typing may have moved on while the list was computed: it still applies if the caret is in (or after) its word.
        if (request.IsCancellationRequested || completions is null || completions.Items.Count == 0 || _completion is not null
            || _editor.CaretOffset < completions.Start || _editor.CaretOffset > _editor.Document.TextLength)
        {
            return;
        }

        var window = new CompletionWindow(_editor.TextArea)
        {
            StartOffset = completions.Start,
            CloseWhenCaretAtBeginning = true,
            MinWidth = 320,
        };
        var items = window.CompletionList.CompletionData;
        var priority = completions.Items.Count;
        foreach (var item in completions.Items)
        {
            items.Add(new Completion(item, priority--));
        }

        window.Closed += (_, _) =>
        {
            if (_completion == window)
            {
                _completion = null;
            }
        };
        _completion = window;
        window.Show();

        // Select the best match for what's already typed.
        var typed = _editor.Document.GetText(completions.Start, Math.Max(0, _editor.CaretOffset - completions.Start));
        window.CompletionList.SelectItem(typed);
    }

    private bool InCommentOrString(int caret)
    {
        var line = _editor.Document.GetLineByOffset(caret);
        var before = _editor.Document.GetText(line.Offset, caret - line.Offset);
        var trimmed = before.TrimStart();
        if (trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith("#:", StringComparison.Ordinal)
            || trimmed.StartsWith("*", StringComparison.Ordinal) || before.Contains("//", StringComparison.Ordinal))
        {
            return true;
        }

        // An odd number of quotes before the caret on this line: inside a string (good enough to avoid noise).
        return before.Count(ch => ch == '"') % 2 == 1;
    }

    private static bool IsIdentifierChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private async void OnPointerHover(object? sender, PointerEventArgs e)
    {
        var position = _editor.GetPositionFromPoint(e.GetPosition(_editor));
        if (position is null || _completion is not null)
        {
            return;
        }

        var offset = _editor.Document.GetOffset(position.Value.Location);
        var problems = _squiggles.At(offset);
        _hoverRequest?.Cancel();
        var request = _hoverRequest = new CancellationTokenSource();

        CodeHover? hover = null;
        if (HoverProvider is { } provider)
        {
            var text = Text;
            try
            {
                hover = await Task.Run(() => provider(text, offset, request.Token), request.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }

        if (request.IsCancellationRequested || (problems.Count == 0 && hover is null))
        {
            return;
        }

        var panel = new StackPanel { Spacing = 6, MaxWidth = 560 };
        foreach (var problem in problems)
        {
            panel.Children.Add(new TextBlock
            {
                Text = $"{problem.Code} {problem.Message}".Trim(),
                TextWrapping = TextWrapping.Wrap,
                Classes = { problem.Severity == "error" ? "error" : "warn", "small" },
            });
        }

        if (hover is not null)
        {
            var paragraphs = hover.Text.Split("\n\n", 2);
            panel.Children.Add(new SelectableTextBlock { Text = paragraphs[0], FontFamily = Mono, FontSize = 12, TextWrapping = TextWrapping.Wrap });
            if (paragraphs.Length > 1)
            {
                panel.Children.Add(new TextBlock { Text = paragraphs[1], TextWrapping = TextWrapping.Wrap, Classes = { "small" } });
            }
        }

        ToolTip.SetTip(_editor, panel);
        ToolTip.SetPlacement(_editor, PlacementMode.Pointer);
        ToolTip.SetIsOpen(_editor, true);
    }

    private void HideHover()
    {
        _hoverRequest?.Cancel();
        if (ToolTip.GetIsOpen(_editor))
        {
            ToolTip.SetIsOpen(_editor, false);
        }

        ToolTip.SetTip(_editor, null);
    }

    private sealed class Completion(CodeCompletionItem item, double priority) : ICompletionData
    {
        public IImage? Image => null;

        public string Text => item.FilterText.Length > 0 ? item.FilterText : item.Label;

        public object Content { get; } = new DockPanel
        {
            Children =
            {
                Docked(new TextBlock { Text = Short(item.Kind), Width = 28, FontSize = 10, Opacity = 0.6, VerticalAlignment = VerticalAlignment.Center }, Dock.Left),
                Docked(new TextBlock { Text = item.Detail ?? "", FontSize = 11, Opacity = 0.6, Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center }, Dock.Right),
                new TextBlock { Text = item.Label, FontFamily = Mono, FontSize = 12.5 },
            },
        };

        public object Description => $"{item.Kind} {item.Label}";

        public double Priority => priority;

        public void Complete(TextArea textArea, ISegment completionSegment, EventArgs insertionRequestEventArgs) =>
            textArea.Document.Replace(completionSegment, item.InsertText);

        private static string Short(string kind) => kind switch
        {
            "class" => "cls",
            "struct" => "str",
            "interface" => "ifc",
            "enum" => "enm",
            "enumMember" => "val",
            "delegate" => "del",
            "method" => "fn",
            "property" => "prop",
            "field" => "fld",
            "event" => "evt",
            "constant" => "const",
            "variable" => "var",
            "namespace" => "ns",
            "typeParameter" => "T",
            "keyword" => "kw",
            "snippet" => "snip",
            _ => "",
        };

        private static T Docked<T>(T control, Dock dock) where T : Control
        {
            DockPanel.SetDock(control, dock);
            return control;
        }
    }

    /// <summary>Wavy underlines under errors and warnings; they move with the text as it's edited.</summary>
    private sealed class Squiggles(TextDocument document, Control host) : IBackgroundRenderer
    {
        private TextSegmentCollection<Marker> _markers = new(document);
        private TextDocument _document = document;

        public KnownLayer Layer => KnownLayer.Selection;

        public void Attach(TextDocument document)
        {
            _document = document;
            _markers = new TextSegmentCollection<Marker>(document);
        }

        public void Set(IReadOnlyList<CodeDiagnostic> diagnostics)
        {
            _markers.Clear();
            var length = _document.TextLength;
            foreach (var d in diagnostics)
            {
                var start = Math.Clamp(d.Start, 0, length);
                var end = Math.Clamp(d.Start + Math.Max(d.Length, 1), start, length);
                if (end == start && start > 0)
                {
                    start--; // at the very end: underline the last character
                }

                _markers.Add(new Marker(d) { StartOffset = start, Length = end - start });
            }
        }

        public IReadOnlyList<CodeDiagnostic> At(int offset) =>
            _markers.FindSegmentsContaining(offset).Select(m => m.Diagnostic).ToList();

        public void Draw(TextView textView, DrawingContext drawingContext)
        {
            if (_markers.Count == 0 || !textView.VisualLinesValid || textView.VisualLines.Count == 0)
            {
                return;
            }

            var first = textView.VisualLines[0].FirstDocumentLine.Offset;
            var last = textView.VisualLines[^1].LastDocumentLine.EndOffset;
            var error = Brush("Danger", Colors.Red);
            var warning = Brush("Warn", Colors.Orange);
            foreach (var marker in _markers.FindOverlappingSegments(first, last - first).OrderBy(m => m.Diagnostic.Severity == "error" ? 1 : 0))
            {
                var pen = new Pen(marker.Diagnostic.Severity == "error" ? error : warning, 1.2);
                foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(textView, marker, false))
                {
                    var geometry = new StreamGeometry();
                    using (var context = geometry.Open())
                    {
                        var y = rect.Bottom - 1.5;
                        context.BeginFigure(new Point(rect.Left, y), false);
                        var up = true;
                        for (var x = rect.Left + 2; x <= Math.Max(rect.Right, rect.Left + 4); x += 2)
                        {
                            context.LineTo(new Point(x, up ? y - 2 : y));
                            up = !up;
                        }

                        context.EndFigure(false);
                    }

                    drawingContext.DrawGeometry(null, pen, geometry);
                }
            }
        }

        private IBrush Brush(string key, Color fallback) =>
            host.TryFindResource(key, host.ActualThemeVariant, out var value) && value is IBrush brush ? brush : new SolidColorBrush(fallback);

        private sealed class Marker(CodeDiagnostic diagnostic) : TextSegment
        {
            public CodeDiagnostic Diagnostic { get; } = diagnostic;
        }
    }
}
