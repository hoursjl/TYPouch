using System.Windows;
using System.Windows.Controls;
using TYSearch.Core.Searching;

namespace TYSearch.App.Search;

// Shell extraction runs off the dispatcher; recycled rows cannot receive an older result's icon.
public sealed class SearchResultIcon : Image
{
    public static readonly DependencyProperty ResultProperty = DependencyProperty.Register(
        nameof(Result), typeof(SearchHit), typeof(SearchResultIcon),
        new PropertyMetadata(null, (sender, _) => ((SearchResultIcon)sender).UpdateIcon()));

    private CancellationTokenSource? _load;
    private int _generation;

    public SearchHit? Result
    {
        get => (SearchHit?)GetValue(ResultProperty);
        set => SetValue(ResultProperty, value);
    }

    public SearchResultIcon()
    {
        Loaded += (_, _) => UpdateIcon();
        Unloaded += (_, _) => { _generation++; _load?.Cancel(); };
    }

    private async void UpdateIcon()
    {
        var generation = ++_generation;
        _load?.Cancel();
        var hit = Result;
        SetCurrentValue(SourceProperty, hit is null ? null : FileIconConverter.GetPlaceholderIcon(hit.FullPath, hit.IsFolder));
        if (hit is null) return;
        var load = new CancellationTokenSource();
        _load = load;
        try
        {
            var icon = await FileIconConverter.GetIconAsync(hit.FullPath, hit.IsFolder, load.Token);
            if (generation == _generation && !load.IsCancellationRequested && icon is not null)
                SetCurrentValue(SourceProperty, icon);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_load, load)) _load = null;
            load.Dispose();
        }
    }
}
