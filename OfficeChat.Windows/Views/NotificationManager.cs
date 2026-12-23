using System.Windows;
using OfficeChat.Models;
using OfficeChat.Services;

namespace OfficeChat.Views;

/// <summary>Складывает всплывающие окна стопкой снизу вверх в правом нижнем углу экрана.</summary>
public sealed class NotificationManager
{
    /// <summary>
    /// Окна висят, пока их не закроют, поэтому на каждого собеседника — одно окно.
    /// Если одновременно пишут больше людей, самое старое окно убирается
    /// (сообщения при этом остаются непрочитанными в главном окне).
    /// </summary>
    private const int MaxVisible = 5;

    private readonly ChatService _chat;
    private readonly Action<Contact> _openConversation;

    // [0] — нижнее (самое старое) окно.
    private readonly List<Window> _windows = new();

    public NotificationManager(ChatService chat, Action<Contact> openConversation)
    {
        _chat = chat;
        _openConversation = openConversation;
    }

    public void Show(Contact contact, ChatMessage message)
    {
        // Этот человек уже висит на экране — дописываем в его окно.
        var existing = _windows.OfType<NotificationWindow>().FirstOrDefault(w => w.Contact == contact && !w.IsClosing);
        if (existing != null)
        {
            existing.AddMessage(message);
            return;
        }

        var window = new NotificationWindow(contact, message);
        window.OpenRequested += w =>
        {
            w.FadeOutAndClose();
            _openConversation(w.Contact);
        };
        window.ReplyRequested += (w, text) => w.AddMessage(_chat.Reply(w.Contact, text));
        AddToStack(window);
    }

    /// <summary>Приглашение в игру с кнопками «Принять / Отклонить».</summary>
    public void ShowGameInvite(BoardGame game, Action<BoardGame> accept, Action<BoardGame> decline)
    {
        var window = new GameInviteWindow(game);
        window.Accepted += w => accept(w.Game);
        window.Declined += w => decline(w.Game);
        AddToStack(window);
    }

    /// <summary>Сработавшее напоминание. Если его окно уже на экране — новое не открываем.</summary>
    public void ShowReminder(Reminder reminder, ReminderService reminders, Action openBoard)
    {
        if (_windows.OfType<ReminderPopupWindow>().Any(w => w.Reminder == reminder && !w.IsClosing)) return;
        var window = new ReminderPopupWindow(reminder);
        window.DoneRequested += w => reminders.Complete(w.Reminder);
        window.SnoozeRequested += (w, anchor) => SnoozeMenu.Show(anchor, w.Reminder, reminders);
        window.OpenRequested += w =>
        {
            w.FadeOutAndClose();
            openBoard();
        };
        window.Dismissed += w => reminders.Dismiss(w.Reminder);
        AddToStack(window);
    }

    /// <summary>Закрыть окна напоминаний, на которые уже ответили (выполнено, отложено, удалено).</summary>
    public void CloseAnsweredReminders(ReminderService reminders)
    {
        foreach (var window in _windows.OfType<ReminderPopupWindow>()
                     .Where(w => !w.IsClosing && (!w.Reminder.IsAlerting || w.Reminder.IsDone ||
                                                  !reminders.Reminders.Contains(w.Reminder)))
                     .ToList())
            window.FadeOutAndClose();
    }

    private long? _lastShipmentSound;

    public void ShowShipment(Window owner, CashService cash, Supplier supplier, ExternalOrder order,
        bool repeat, Action<Supplier, string> open)
    {
        var existing = _windows.OfType<ShipmentWindow>().FirstOrDefault(w => w.Supplier == supplier);
        var window = existing ?? new ShipmentWindow(owner, cash, supplier, open);
        window.Add(order, repeat);
        if (existing == null) AddToStack(window);
        // Пакет новых накладных не должен звучать несколько раз подряд.
        var now = Environment.TickCount64;
        if (cash.Notifications.For(supplier.Id).Sound && (_lastShipmentSound == null || now - _lastShipmentSound >= 1500))
        {
            _lastShipmentSound = now;
            System.Media.SystemSounds.Exclamation.Play();
        }
    }

    public void RefreshShipments(IEnumerable<Supplier> suppliers)
    {
        foreach (var window in _windows.OfType<ShipmentWindow>().ToList())
            if (suppliers.Contains(window.Supplier)) window.Refresh();
            else window.FadeOutAndClose();
    }

    private void AddToStack<T>(T window) where T : Window, IStackedPopup
    {
        window.SizeChanged += (_, _) => Layout();
        window.Closed += (_, _) =>
        {
            _windows.Remove(window);
            Layout();
        };

        _windows.Add(window);

        // Приглашения не вытесняем — на них нужно ответить.
        foreach (var old in Popups.OfType<NotificationWindow>().Where(w => !w.IsClosing)
                     .SkipLast(MaxVisible).ToList())
            old.FadeOutAndClose();

        var area = SystemParameters.WorkArea;
        window.Left = area.Right - window.Width;
        window.Top = area.Bottom;
        window.Show();
        Layout();
    }

    private IEnumerable<IStackedPopup> Popups => _windows.Cast<IStackedPopup>();

    /// <summary>Сообщение удалили — убираем его из всплывающих окон.</summary>
    public void Remove(ChatMessage message)
    {
        foreach (var window in Popups.OfType<NotificationWindow>().ToList())
            window.RemoveMessage(message);
    }

    /// <summary>Закрывает окна о переписке, которую открыли в главном окне.</summary>
    public void CloseFor(Contact contact)
    {
        foreach (var window in Popups.OfType<NotificationWindow>().Where(w => w.Contact == contact).ToList())
            window.FadeOutAndClose();
    }

    public void CloseAll()
    {
        foreach (var window in _windows.ToList())
            window.Close();
    }

    private void Layout()
    {
        var area = SystemParameters.WorkArea;
        var bottom = area.Bottom;
        var right = area.Right;
        double columnWidth = 0;
        foreach (var window in _windows)
        {
            // Не прячем новые уведомления за верхней границей экрана.
            if (bottom - window.ActualHeight < area.Top && columnWidth > 0)
            {
                right -= columnWidth;
                bottom = area.Bottom;
                columnWidth = 0;
            }
            columnWidth = Math.Max(columnWidth, window.ActualWidth);
            window.Left = Math.Max(area.Left, right - window.ActualWidth);
            window.Top = Math.Max(area.Top, bottom - window.ActualHeight);
            bottom = window.Top;
        }
    }
}
