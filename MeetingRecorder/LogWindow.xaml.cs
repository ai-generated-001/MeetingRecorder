using System.Collections.Specialized;
using System.Linq;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Threading;
using MeetingRecorder.Services;
using MeetingRecorder.ViewModels;

namespace MeetingRecorder;

public partial class LogWindow : Window
{
    private static readonly System.Windows.Media.FontFamily TimestampFontFamily = new("Consolas, Courier New");
    private readonly AppLogger _appLogger;

    public LogWindow(LogViewModel viewModel, AppLogger appLogger)
    {
        _appLogger = appLogger;
        DataContext = viewModel;
        InitializeComponent();
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        RebuildDocument();
        // Subscribe for live updates and smart auto-scroll
        _appLogger.Entries.CollectionChanged += OnLogEntriesChanged;
        // Scroll to the end once the populated FlowDocument layout is measured
        ScrollToBottomIfUnselected();
    }

    private void OnLogEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                bool shouldAutoScroll = IsNearBottom() && LogRichTextBox.Selection.IsEmpty;
                if (e.NewItems != null)
                {
                    foreach (LogEntry entry in e.NewItems)
                    {
                        LogDocument.Blocks.Add(CreateLogParagraph(entry));
                    }
                }

                if (shouldAutoScroll)
                {
                    ScrollToBottomIfUnselected();
                }
                break;

            case NotifyCollectionChangedAction.Remove:
                if (e.OldItems != null && e.OldStartingIndex >= 0)
                {
                    for (int i = 0; i < e.OldItems.Count; i++)
                    {
                        var block = LogDocument.Blocks.ElementAtOrDefault(e.OldStartingIndex);
                        if (block != null)
                        {
                            LogDocument.Blocks.Remove(block);
                        }
                    }
                }
                else
                {
                    RebuildDocument();
                }
                break;

            default:
                RebuildDocument();
                break;
        }
    }

    private void ScrollToBottomIfUnselected()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (LogRichTextBox.Selection.IsEmpty)
            {
                LogRichTextBox.ScrollToEnd();
            }
        });
    }

    private void RebuildDocument()
    {
        LogDocument.Blocks.Clear();
        foreach (var entry in _appLogger.Entries)
        {
            LogDocument.Blocks.Add(CreateLogParagraph(entry));
        }
    }

    private bool IsNearBottom()
    {
        return LogRichTextBox.ExtentHeight <= LogRichTextBox.ViewportHeight ||
               LogRichTextBox.VerticalOffset + LogRichTextBox.ViewportHeight >= LogRichTextBox.ExtentHeight - 24;
    }

    private static Paragraph CreateLogParagraph(LogEntry entry)
    {
        var timestampRun = new Run($"{entry.TimestampText} ")
        {
            FontFamily = TimestampFontFamily
        };
        timestampRun.SetResourceReference(TextElement.ForegroundProperty, "TextSecondaryBrush");

        var iconRun = new Run($"{entry.Icon} ");

        var messageRun = new Run(entry.Message);
        messageRun.SetResourceReference(TextElement.ForegroundProperty, "WindowForegroundBrush");

        var paragraph = new Paragraph
        {
            Margin = new Thickness(0, 2, 0, 2)
        };
        paragraph.Inlines.Add(timestampRun);
        paragraph.Inlines.Add(iconRun);
        paragraph.Inlines.Add(messageRun);
        return paragraph;
    }

    protected override void OnClosed(EventArgs e)
    {
        _appLogger.Entries.CollectionChanged -= OnLogEntriesChanged;
        if (DataContext is System.IDisposable disposable)
        {
            disposable.Dispose();
        }
        base.OnClosed(e);
    }

    private void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        _appLogger.Entries.Clear();
    }
}
