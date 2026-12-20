using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using OfficeChat.Services;

namespace OfficeChat.Views;

public static class ChatPreview
{
    private static readonly SemaphoreSlim Workers = new(2);
    // Таблицы доступны только из UI. В фон передаётся только путь к файлу.
    private static readonly Dictionary<string, Task<BitmapImage?>> Pending = [];
    private static readonly Dictionary<string, BitmapImage> Cache = [];
    private static readonly Queue<string> Keys = new();
    public static readonly DependencyProperty PathProperty = DependencyProperty.RegisterAttached(
        "Path", typeof(string), typeof(ChatPreview), new PropertyMetadata(null, Changed));

    public static void SetPath(Image image, string? value) => image.SetValue(PathProperty, value);
    public static string? GetPath(Image image) => (string?)image.GetValue(PathProperty);

    private static async void Changed(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var image = (Image)sender;
        image.Source = null;
        if (args.NewValue is not string { Length: > 0 } path) return;
        if (Cache.TryGetValue(path, out var cached)) { image.Source = cached; return; }
        try
        {
            if (!Pending.TryGetValue(path, out var task))
                Pending[path] = task = Decode(path);
            var result = await task;
            if (result == null || GetPath(image) != path) return;
            if (Cache.TryAdd(path, result))
            {
                Keys.Enqueue(path);
                if (Keys.Count > 64) Cache.Remove(Keys.Dequeue());
            }
            var scroll = Ancestor<ScrollViewer>(image);
            var atEnd = scroll != null && scroll.ScrollableHeight - scroll.VerticalOffset < 2;
            image.Source = result;
            if (atEnd && image.IsVisible) scroll!.ScrollToEnd();
        }
        catch (Exception ex) { Log.Warn("Не удалось загрузить превью", ex); }
        finally { Pending.Remove(path); }
    }

    private static async Task<BitmapImage?> Decode(string path)
    {
        await Workers.WaitAsync();
        try { return await Task.Run(() => ImageThumbnailConverter.Load(path, 640)); }
        finally { Workers.Release(); }
    }

    private static T? Ancestor<T>(DependencyObject child) where T : DependencyObject
    {
        for (var p = System.Windows.Media.VisualTreeHelper.GetParent(child); p != null;
             p = System.Windows.Media.VisualTreeHelper.GetParent(p))
            if (p is T found) return found;
        return null;
    }
}
