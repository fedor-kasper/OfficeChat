using System.Windows;
using System.Windows.Controls;
using OfficeChat.Models;

namespace OfficeChat.Views;

public partial class MainWindow
{
    // Оставляем готовые контейнеры рядом с активной лентой. MessageWindow продолжает
    // получать добавления, удаления и очистку, пока пользователь в другой переписке.
    private readonly List<(Contact Contact, MessageWindow Page, ItemsControl View)> _timelines = [];
    private ItemsControl MessagesList => _timelines[^1].View;

    private MessageWindow ActivateTimeline(Contact contact)
    {
        var index = _timelines.FindIndex(t => t.Contact == contact);
        if (index >= 0)
        {
            var cached = _timelines[index];
            _timelines.RemoveAt(index);
            _timelines.Add(cached);
        }
        else
        {
            var page = new MessageWindow(contact, 18);
            var view = new ItemsControl
            {
                DataContext = contact,
                ItemTemplate = (DataTemplate)FindResource("MessageTemplate"),
                ItemsSource = page.Items
            };
            _timelines.Add((contact, page, view));
            TimelineHost.Children.Add(view);
        }
        _window = _timelines[^1].Page;
        MessagesList.Visibility = Visibility.Visible;
        TrimTimelines();
        return _window;
    }

    private void TrimTimelines()
    {
        foreach (var item in _timelines.ToArray())
        {
            if (item.Page == _window) continue;
            if (_timelines.Count <= 4 && item.Page.Items.Count <= 60 && _chat.Contacts.Contains(item.Contact)) continue;
            item.Page.Dispose();
            item.View.ItemsSource = null;
            TimelineHost.Children.Remove(item.View);
            _timelines.Remove(item);
        }
    }
}
