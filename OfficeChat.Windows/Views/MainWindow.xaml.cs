using System.IO;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using OfficeChat.Client;
using OfficeChat.Models;
using OfficeChat.Services;

namespace OfficeChat.Views;

public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly ChatService _chat;
    private readonly NotificationManager _notifications;
    private readonly TrayIcon _tray;
    private readonly GameService _games;
    private readonly UpdateService _updates;
    private readonly ReminderService _reminders;
    private readonly CashService _cash;
    // Выбор поставщика сам снимает выбор переписки — доску напоминаний тогда не показываем.
    private bool _openingSupplier;
    private Contact? _current;
    // Какие сообщения открытой переписки на экране (последние; раньше — по «Показать более ранние»).
    private MessageWindow? _window;
    // Изображения, выбранные для отправки (полоса над полем ввода).
    private readonly ObservableCollection<PendingAttachment> _attachments = new();
    private bool _exiting;
    // Сообщение, на которое отвечаем, и сообщение, которое редактируем (не больше одного из двух).
    private ChatMessage? _replyTo;
    private ChatMessage? _editing;
    // Что было в поле ввода до начала редактирования — вернём после.
    private string _draftBeforeEdit = "";
    // Текст в поле ввода меняет сама программа (начало и конец редактирования) — это не набор текста.
    private bool _settingInput;
    private bool _trayHintShown;

    // Аккаунт, с которым работаем (null — без аккаунта, как раньше).
    private readonly SavedAccount? _account;

    public MainWindow(AppSettings settings, ServerSession? session = null, SavedAccount? account = null)
    {
        InitializeComponent();
        Icon = AppIcon.CreateImageSource();
        _settings = settings;
        ApplyLook();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && LookPanel.IsVisible)
            {
                LookPanel.Visibility = Visibility.Collapsed;
                e.Handled = true;
            }
        };
        _account = account;
        MyNameText.Text = settings.DisplayName;

        _chat = new ChatService(settings)
        {
            IsConversationVisible = contact =>
                contact == _current && IsVisible && IsActive && WindowState != WindowState.Minimized,
        };
        if (session != null)
        {
            _chat.UseServer(session);
            FavoritesButton.Visibility = Visibility.Visible;
            _chat.ServerStateChanged += UpdateServerStatus;
            _chat.SessionExpired += OnSessionExpired;
            UpdateServerStatus();
        }
        _chat.PresenceChanged += OnPresenceChanged;
        _chat.MessageReceived += OnMessageReceived;
        ContactsList.ItemsSource = _chat.Contacts;
        // Список упорядочен по последнему сообщению: открытая переписка, переехав вверх, остаётся выбранной.
        _chat.Contacts.CollectionChanged += (_, e) =>
        {
            if (e.Action is NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Reset) TrimTimelines();
            if (e.Action == NotifyCollectionChangedAction.Move && _current != null && e.OldItems?.Contains(_current) == true &&
                ContactsList.SelectedItem != _current)
                ContactsList.SelectedItem = _current;
        };

        _notifications = new NotificationManager(_chat, OpenConversation);
        _chat.MessageRemoved += (_, message) =>
        {
            _notifications.Remove(message);
            if (message == _replyTo || message == _editing) CancelCompose();
        };

        _games = new GameService(_chat);
        _games.InviteReceived += OnGameInvite;
        _games.OpponentMoved += OnOpponentMoved;
        _games.GameChanged += contact =>
        {
            if (_current?.Peer != null && contact.Peer?.Id == _current.Peer.Id)
                GameView.Show(_games.GameFor(_current));
        };
        GameView.Attach(_games);

        _tray = new TrayIcon();
        _tray.OpenRequested += ShowFromTray;
        _tray.NewReminderRequested += () => RemindersView.CreateFromTray();
        _tray.RemindersRequested += () => ShowReminders();
        _tray.ExitRequested += ExitApplication;
        _chat.UnreadChanged += OnUnreadChanged;
        TaskbarItemInfo = new System.Windows.Shell.TaskbarItemInfo();

        AttachmentsList.ItemsSource = _attachments;
        _attachments.CollectionChanged += (_, _) =>
            AttachmentsBar.Visibility = _attachments.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        // Ctrl+V, Shift+Insert и «Вставить» из меню: если в буфере изображение — прикрепляем его.
        CommandManager.AddPreviewCanExecuteHandler(InputBox, InputBox_PreviewCanPaste);
        CommandManager.AddPreviewExecutedHandler(InputBox, InputBox_PreviewPaste);

        _chat.Start();
        _ = CheckFirewallAsync();

        _reminders = new ReminderService(_chat);
        _reminders.ReminderDue += reminder => _notifications.ShowReminder(reminder, _reminders, ShowReminders);
        _reminders.ReminderReceived += OnReminderReceived;
        _reminders.Changed += () =>
        {
            _notifications.CloseAnsweredReminders(_reminders);
            UpdateRemindersButton();
            OnUnreadChanged();
        };
        RemindersView.Attach(_reminders, () => _chat.People);
        _reminders.Start();
        UpdateRemindersButton();

        _cash = new CashService(settings) { LocalSite = CashView.ResolveSite };
        CashView.Attach(_cash);
        CashView.Closed += ShowReminders;
        _cash.Changed += UpdateCashSidebar;
        _cash.ShipmentDue += (supplier, order, repeat) =>
            _notifications.ShowShipment(this, _cash, supplier, order, repeat, OpenShipment);
        _cash.NotificationSettingsChanged += () =>
        {
            UpdateAlertButton();
            _notifications.RefreshShipments(_cash.Suppliers.Where(s => _cash.NotificationsEnabled(s) && !_cash.QuietNow));
        };
        _cash.Changed += () => _notifications.RefreshShipments(_cash.Suppliers);
        _cash.PeersChanged += UpdateCashSidebar;
        ApplyCashMode();

        // Обновление ставится, только когда окно свёрнуто в трей и ничего не прервётся.
        _updates = new UpdateService(_chat,
            () => !IsVisible && !_games.HasActiveGames && !_chat.HasTransfersInProgress,
            ExitApplication);

        Activated += (_, _) =>
        {
            if (_current != null) _chat.MarkRead(_current);
        };
        // Не каждый переход фокуса: только показ из трея и восстановление свёрнутого окна.
        var wasMinimized = WindowState == WindowState.Minimized;
        StateChanged += (_, _) =>
        {
            var minimized = WindowState == WindowState.Minimized;
            if (wasMinimized && !minimized && IsVisible) _ = _cash.RefreshSitesAsync();
            wasMinimized = minimized;
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && WindowState != WindowState.Minimized) _ = _cash.RefreshSitesAsync();
        };

        OnPresenceChanged();
    }

    private void OnPresenceChanged()
    {
        var count = _chat.OnlineCount;
        OnlineCountText.Text = count == 0 ? "В СЕТИ НИКОГО НЕТ" : $"В СЕТИ: {count}";
        UpdateChatHeader();
    }

    private void OnMessageReceived(Contact contact, ChatMessage message)
    {
        // Если эта переписка уже открыта перед глазами или уведомления по ней выключены — всплывать незачем.
        if (!_chat.IsConversationVisible(contact) && !contact.IsMuted)
            _notifications.Show(contact, message);
    }

    /// <summary>Число непрочитанных — на значке в трее и на кнопке программы в панели задач.</summary>
    private void OnUnreadChanged()
    {
        // Сработавшие срочные напоминания тоже заставляют значок мигать.
        var unread = _chat.TotalUnread + (_reminders?.AttentionCount ?? 0);
        ChatBadge.Visibility = _chat.TotalUnread > 0 ? Visibility.Visible : Visibility.Collapsed;
        ChatBadgeText.Text = _chat.TotalUnread.ToString();
        _tray.SetUnread(unread);
        TaskbarItemInfo.Overlay = unread > 0 ? AppIcon.CreateTaskbarOverlay(unread) : null;
        TaskbarItemInfo.Description = unread > 0 ? $"Непрочитанных: {unread}" : "";
        UpdateMuteButton();
    }

    // ---- Брандмауэр ----

    private async Task CheckFirewallAsync()
    {
        var port = _chat.MessagingPort;
        var state = await Task.Run(() => FirewallService.Check(port));
        FirewallBanner.Visibility = state == FirewallState.Blocked ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void AllowFirewall_Click(object sender, RoutedEventArgs e)
    {
        FirewallButton.IsEnabled = false;
        try
        {
            var ok = await Task.Run(FirewallService.AllowIncoming);
            await CheckFirewallAsync();
            if (!ok)
                MessageBox.Show(this,
                    "Правило не добавлено: нужны права администратора.\n\n" +
                    "Если у вас их нет, попросите администратора разрешить OfficeChat в брандмауэре Windows " +
                    "(Панель управления → Брандмауэр Защитника Windows → Разрешение взаимодействия с приложением).",
                    "OfficeChat", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            FirewallButton.IsEnabled = true;
        }
    }

    // ---- Мини-игры ----

    /// <summary>Кнопка «Сыграть» — меню с играми.</summary>
    private void InviteToGame_Click(object sender, RoutedEventArgs e)
    {
        if (_current is not { CanInviteToGame: true } || sender is not Button button) return;
        var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var kind in new[] { GameKind.TicTacToe, GameKind.Checkers, GameKind.Battleship })
        {
            var item = new MenuItem { Header = BoardGame.TitleOf(kind) };
            item.Click += (_, _) => InviteToGame(kind);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void InviteToGame(GameKind kind)
    {
        if (_current is not { CanInviteToGame: true } contact) return;
        if (_games.ActiveGameWith(contact) != null)
        {
            ShowNotice("С этим собеседником уже идёт партия — сначала закончите её.");
            return;
        }
        _games.Invite(contact, kind);
        GameView.Show(_games.GameFor(contact));
    }

    private void OnGameInvite(BoardGame game)
    {
        // Переписка с пригласившим открыта на экране — кнопки «Принять / Отклонить» уже видны в панели.
        if (_chat.IsConversationVisible(game.Opponent)) return;
        _notifications.ShowGameInvite(game, AcceptGame, _games.Decline);
    }

    /// <summary>Приняли во всплывающем окне — открываем переписку, где идёт игра.</summary>
    private void AcceptGame(BoardGame game)
    {
        _games.Accept(game);
        OpenConversation(game.Opponent);
    }

    /// <summary>Соперник сходил, а переписка не на экране — напоминаем, что наш ход.</summary>
    private void OnOpponentMoved(BoardGame game)
    {
        if (_chat.IsConversationVisible(game.Opponent)) return;
        _notifications.Show(game.Opponent, new ChatMessage
        {
            Id = Guid.NewGuid(),
            IsOutgoing = false,
            Text = game is BattleshipGame ? "🎮 Морской бой: ваш выстрел" : $"🎮 {game.Title}: ваш ход",
            Timestamp = DateTime.Now,
            Kind = MessageKind.Game,
        });
    }

    // ---- Трей и всплывающие окна ----

    /// <summary>Показывает окно (в том числе из трея) и открывает переписку.</summary>
    private void Favorites_Click(object sender, RoutedEventArgs e) => OpenConversation(_chat.Favorites());

    public void OpenConversation(Contact contact)
    {
        Navigate(false);
        ShowFromTray();
        ContactsList.SelectedItem = contact;
        ContactsList.ScrollIntoView(contact);
    }

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        if (_current != null)
            _notifications.CloseFor(_current);
    }

    /// <summary>Программа только что обновилась по сети — сообщаем об этом в трее.</summary>
    public void NotifyUpdated() =>
        _tray.ShowHint("OfficeChat обновлён", $"Установлена версия {_updates.CurrentVersion}.");

    /// <summary>Настоящий выход (из меню трея или при завершении работы Windows).</summary>
    public void ExitApplication()
    {
        _exiting = true;
        Close();
    }

    // ---- Выбор собеседника ----

    private void ContactsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_chat.IsReordering) return;
        if (_current != null)
        {
            _current.Messages.CollectionChanged -= OnCurrentMessagesChanged;
            _current.PropertyChanged -= OnCurrentContactChanged;
        }
        if (_window != null)
        {
            _window.HasMoreChanged -= UpdateLoadOlder;
            MessagesList.Visibility = Visibility.Collapsed;
        }
        _window = null;
        TrimTimelines();

        CancelCompose();
        _current = ContactsList.SelectedItem as Contact;
        NoticeText.Visibility = Visibility.Collapsed;
        // Прикреплённое к одной переписке не должно случайно уйти в другую.
        _attachments.Clear();

        if (_current == null)
        {
            // Переписка не выбрана — на её месте доска напоминаний (или поставщик в режиме «Касса»).
            ChatPanel.Visibility = Visibility.Collapsed;
            if (_openingSupplier) return;
            RemindersView.Visibility = Visibility.Visible;
            RemindersView.Refresh();
            return;
        }
        RemindersView.Visibility = Visibility.Collapsed;
        CashView.Visibility = Visibility.Collapsed;
        SuppliersList.SelectedItem = null;

        _current.Messages.CollectionChanged += OnCurrentMessagesChanged;
        _current.PropertyChanged += OnCurrentContactChanged;

        ChatPanel.Visibility = Visibility.Visible;
        Enter(ChatPanel);
        ChatPanel.DataContext = _current;
        // На экране — только последние сообщения: переписка с большой историей открывается сразу.
        _window = ActivateTimeline(_current);
        _window.HasMoreChanged += UpdateLoadOlder;
        UpdateLoadOlder();

        UpdateChatHeader();
        UpdateMessagesHint();
        MessagesScroll.ScrollToEnd();
        _chat.MarkRead(_current);
        _notifications.CloseFor(_current);
        GameView.Show(_games.GameFor(_current));
        InputBox.Focus();
    }

    private void OnCurrentContactChanged(object? sender, PropertyChangedEventArgs e) => UpdateChatHeader();

    private void OnCurrentMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        UpdateMessagesHint();
        // Новое сообщение в конце — прокручиваем вниз; подгрузка старых вставляет в начало и не прокручивает.
        if (e.Action == NotifyCollectionChangedAction.Add && e.NewStartingIndex == _current!.Messages.Count - 1)
            MessagesScroll.ScrollToEnd();
    }

    private void UpdateChatHeader()
    {
        if (_current == null) return;

        ChatTitleText.Text = _current.IsEveryone ? "Сообщение всем" : _current.Title;
        MuteButton.Visibility = _current.IsFavorites ? Visibility.Collapsed : Visibility.Visible;
        if (_current.IsFavorites)
        {
            ChatStatusText.Text = _chat.IsServerConnected ? "Заметки и файлы на ваших устройствах" : "Ожидаем подключения к серверу";
            return;
        }
        UpdateMuteButton();
        if (_current.IsTyping)
        {
            ChatStatusText.Text = _current.TypingText;
            return;
        }
        if (_current.Group is { } group)
        {
            var others = group.Members.Where(m => m.Id != _chat.MyId).Select(m => m.Name);
            ChatStatusText.Text = $"{group.StatusText} · {string.Join(", ", others.Prepend("вы"))}";
        }
        else if (_current.IsEveryone)
        {
            var count = _chat.OnlineCount;
            ChatStatusText.Text = count == 0
                ? "Сейчас никого нет в сети"
                : $"Получат {count} {Plural(count, "человек", "человека", "человек")} в сети — " +
                  "сообщение появится в личной переписке с каждым";
        }
        else
        {
            ChatStatusText.Text = _current.StatusLine;
        }
    }

    private void UpdateMuteButton()
    {
        if (_current is not { IsEveryone: false } contact) return;
        // Выключенные уведомления подписываем словами: значки 🔔 и 🔕 в мелком шрифте легко спутать.
        MuteButton.Content = contact.IsMuted ? "🔕 Уведомления выключены" : "🔔";
        MuteButton.ToolTip = contact.IsMuted
            ? "Уведомления выключены: сообщения приходят без всплывающих окон. Нажмите, чтобы включить"
            : "Выключить уведомления от этой переписки";
    }

    private void ToggleMute_Click(object sender, RoutedEventArgs e)
    {
        if (_current is { IsEveryone: false } contact)
            _chat.SetMuted(contact, !contact.IsMuted);
    }

    private void UpdateMessagesHint()
    {
        if (_current == null) return;
        MessagesHintText.Text = _current.IsEveryone
            ? "Напишите сообщение — его получит каждый, кто сейчас в сети."
            : _current.Messages.Count == 0 ? "Сообщений пока нет." : "";
    }

    // ---- Отправка ----

    private void InputBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Enter — отправить, Shift+Enter — новая строка.
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            SendCurrent();
        }
        else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            // Ctrl+Enter — отправить тихо.
            e.Handled = true;
            SendCurrent(quiet: true);
        }
        else if (e.Key == Key.Escape && ComposeBar.Visibility == Visibility.Visible)
        {
            e.Handled = true;
            CancelCompose();
        }
        else if (e.Key == Key.Up && Keyboard.Modifiers == ModifierKeys.None && InputBox.Text.Length == 0 &&
                 _editing == null && _current?.Messages.LastOrDefault(m => m.CanEdit) is { } last)
        {
            // Стрелка вверх в пустом поле — исправить своё последнее сообщение (как в Telegram).
            e.Handled = true;
            StartEdit(last);
        }
    }

    private void Send_Click(object sender, RoutedEventArgs e) => SendCurrent();

    private void InputBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        // Сообщаем собеседнику «печатает…», только когда набирают текст, а не когда поле очистилось после отправки.
        if (_current != null && !_settingInput && InputBox.Text.Length > 0 && InputBox.IsKeyboardFocusWithin)
            _chat.NotifyTyping(_current);
    }

    private async void SendCurrent(bool quiet = false)
    {
        quiet |= QuietToggle.IsChecked == true;
        var text = InputBox.Text.Trim();
        var contact = _current;
        if (contact != null && _editing != null)
        {
            FinishEdit(contact, text);
            return;
        }
        if (contact == null || (text.Length == 0 && _attachments.Count == 0)) return;

        // Ответ привязываем к первому, что уходит: к тексту или к первому вложению.
        var replyTo = _replyTo;
        CancelCompose();
        // «Тихо» — только для этого сообщения, чтобы следующее случайно не ушло тихим.
        QuietToggle.IsChecked = false;

        int recipients;
        if (_attachments.Count > 0)
        {
            // Одно вложение — текст становится подписью к нему (как в Telegram).
            // Несколько — уходят по очереди, а текст следом отдельным сообщением.
            var items = _attachments.ToList();
            var caption = items.Count == 1 ? text : "";
            _attachments.Clear();
            InputBox.Clear();
            recipients = 0;
            foreach (var item in items)
            {
                if (item.IsImage)
                    recipients = _chat.SendImage(contact, item.Data!, item.FileName, caption, replyTo, quiet);
                else
                {
                    // Большой файл сначала копируется в хранилище программы — это может занять время.
                    if (item.Size > 50 * 1024 * 1024) ShowNotice($"Подготовка «{item.FileName}» к отправке…");
                    try
                    {
                        recipients = await _chat.SendFileAsync(contact, item.SourcePath!, caption, replyTo, quiet);
                    }
                    catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
                    {
                        Log.Error($"Не удалось подготовить файл {item.SourcePath} к отправке", ex);
                        ShowNotice($"Не удалось отправить «{item.FileName}»: {ex.Message}");
                        return;
                    }
                }
                replyTo = null;
            }
            if (items.Count > 1 && text.Length > 0)
                _chat.Send(contact, text, quiet: quiet);
        }
        else
        {
            recipients = _chat.Send(contact, text, replyTo, quiet);
        }
        if (contact != _current) return;

        if (_current.IsEveryone)
        {
            if (recipients == 0)
            {
                ShowNotice("Сейчас никого нет в сети — сообщение не отправлено.");
                return;
            }
            ShowNotice($"Отправлено {recipients} {Plural(recipients, "получателю", "получателям", "получателям")}.");
        }
        else if (!_current.IsOnline)
        {
            ShowNotice($"{_current.Title} сейчас не в сети. Сообщение будет доставлено, когда компьютер появится; " +
                       "до этого отправку можно отменить.");
        }
        else
        {
            NoticeText.Visibility = Visibility.Collapsed;
        }

        InputBox.Clear();
        InputBox.Focus();
    }

    // ---- Вложения: прикрепление ----

    private void Attach_Click(object sender, RoutedEventArgs e)
    {
        var patterns = string.Join(";", ImageStore.Extensions.Select(x => "*" + x));
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Выберите файлы или изображения",
            Filter = $"Все файлы (*.*)|*.*|Изображения ({patterns})|{patterns}",
            Multiselect = true,
        };
        if (dialog.ShowDialog(this) != true) return;

        var errors = new List<string>();
        AddAttachments(PendingAttachment.FromFiles(dialog.FileNames, errors), errors);
    }

    private void AddAttachments(List<PendingAttachment> images, List<string> errors)
    {
        foreach (var image in images)
        {
            // Тот же файл дважды не прикрепляем (например, Ctrl+V нажали повторно).
            if (image.SourcePath != null && _attachments.Any(a => a.SourcePath == image.SourcePath)) continue;
            _attachments.Add(image);
        }

        if (errors.Count > 0)
            ShowNotice("Не прикреплено: " + string.Join("; ", errors));
        else if (images.Count > 0)
            ShowNotice(_attachments.Count == 1
                ? $"{(_attachments[0].IsImage ? "Изображение" : "Файл")} прикреплён(о). Напишите подпись (необязательно) и нажмите «Отправить»."
                : $"Прикреплено: {_attachments.Count}. Нажмите «Отправить».");
        InputBox.Focus();
    }

    private void RemoveAttachment_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is PendingAttachment image)
            _attachments.Remove(image);
        if (_attachments.Count == 0) NoticeText.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Вставлять ли из буфера как вложение. Если там есть текст (Word, Excel кладут ещё и картинку),
    /// вставляем текст как обычно; скопированные файлы и скриншоты — прикрепляем.
    /// </summary>
    private static bool ClipboardHasImageToAttach()
    {
        try
        {
            var data = Clipboard.GetDataObject();
            if (data == null || !PendingAttachment.ContainsAttachment(data)) return false;
            return data.GetDataPresent(DataFormats.FileDrop) || !data.GetDataPresent(DataFormats.UnicodeText);
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            return false;
        }
    }

    private void InputBox_PreviewCanPaste(object sender, CanExecuteRoutedEventArgs e)
    {
        if (e.Command != ApplicationCommands.Paste || !ClipboardHasImageToAttach()) return;
        e.CanExecute = true;
        e.Handled = true;
    }

    private void InputBox_PreviewPaste(object sender, ExecutedRoutedEventArgs e)
    {
        if (e.Command != ApplicationCommands.Paste || !ClipboardHasImageToAttach()) return;
        e.Handled = true;

        var errors = new List<string>();
        var data = Clipboard.GetDataObject();
        var images = data == null ? new List<PendingAttachment>() : PendingAttachment.FromDataObject(data, errors);
        AddAttachments(images, errors);
    }

    // ---- Изображения: перетаскивание файлов в окно ----

    private void ChatPanel_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (_current == null || !PendingAttachment.ContainsAttachment(e.Data)) return;
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
        DropOverlay.Visibility = Visibility.Visible;
    }

    private void ChatPanel_PreviewDragLeave(object sender, DragEventArgs e)
    {
        // DragLeave приходит и при переходе между дочерними элементами — прячем, только если курсор вышел из панели.
        var position = e.GetPosition(ChatPanel);
        if (position.X <= 0 || position.Y <= 0 || position.X >= ChatPanel.ActualWidth || position.Y >= ChatPanel.ActualHeight)
            DropOverlay.Visibility = Visibility.Collapsed;
    }

    private void ChatPanel_PreviewDrop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (_current == null || !PendingAttachment.ContainsAttachment(e.Data)) return;
        e.Handled = true;

        var errors = new List<string>();
        AddAttachments(PendingAttachment.FromDataObject(e.Data, errors), errors);
        Activate();
    }

    // ---- Стикеры ----

    private StickerPicker? _stickerPicker;

    private void Stickers_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null) return;
        if (_stickerPicker == null)
        {
            _stickerPicker = new StickerPicker(_settings);
            _stickerPicker.StickerChosen += SendSticker;
            _stickerPicker.AddPackRequested += AddStickerPack;
            _stickerPicker.DeletePackRequested += DeleteStickerPack;
            StickerPopup.Child = _stickerPicker;
        }
        _stickerPicker.Reload();
        StickerPopup.IsOpen = true;
    }

    private void SendSticker(Sticker sticker)
    {
        StickerPopup.IsOpen = false;
        var contact = _current;
        if (contact == null) return;
        byte[] data;
        try
        {
            data = sticker.Load();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowNotice($"Не удалось прочитать стикер: {ex.Message}");
            return;
        }
        var replyTo = _editing == null ? _replyTo : null;
        if (_editing == null) CancelCompose();
        var quiet = QuietToggle.IsChecked == true;
        QuietToggle.IsChecked = false;
        var extension = sticker.Id.StartsWith("builtin/", StringComparison.Ordinal) ? ".png" : Path.GetExtension(sticker.Id);
        var recipients = _chat.SendImage(contact, data, StickerPicker.PrettyName(sticker.Name) + extension, "",
            replyTo, quiet, sticker: true);
        StickerStore.MarkUsed(_settings, sticker);
        if (contact.IsEveryone && recipients == 0)
            ShowNotice("Сейчас никого нет в сети — стикер не отправлен.");
        InputBox.Focus();
    }

    private void AddStickerPack()
    {
        StickerPopup.IsOpen = false;
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Папка с картинками для набора стикеров" };
        if (dialog.ShowDialog(this) != true) return;
        var path = dialog.FolderName;
        try
        {
            var count = StickerStore.AddPackFromFolder(path);
            ShowNotice(count == 0
                ? "В папке нет подходящих картинок (PNG, JPG, GIF, WEBP до 2 МБ)."
                : $"Набор «{Path.GetFileName(path.TrimEnd('\\', '/'))}» добавлен: {count} {Plural(count, "стикер", "стикера", "стикеров")}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error($"Не удалось добавить набор стикеров из {path}", ex);
            ShowNotice($"Не удалось добавить набор: {ex.Message}");
        }
    }

    private void DeleteStickerPack(StickerPack pack)
    {
        StickerPopup.IsOpen = false;
        if (MessageBox.Show(this, $"Удалить набор стикеров «{pack.Title}»?", "Стикеры", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        StickerStore.DeletePack(pack);
        ShowNotice($"Набор «{pack.Title}» удалён.");
    }

    private void SaveSticker_Click(object sender, RoutedEventArgs e)
    {
        if (MessageOf(sender) is not { } message) return;
        try
        {
            StickerStore.SaveToMyStickers(message.ImagePath, message.FileName);
            ShowNotice($"Добавлено в «{StickerStore.MyPackTitle}» — набор в меню 😊.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowNotice($"Не удалось сохранить стикер: {ex.Message}");
        }
    }

    // ---- Изображения: просмотр и сохранение ----

    private static ChatMessage? MessageOf(object sender) => (sender as FrameworkElement)?.DataContext as ChatMessage;

    private void FavoriteMenu_Loaded(object sender, RoutedEventArgs e)
    {
        ((MenuItem)sender).Visibility = _chat.IsServerMode && _current is { IsFavorites: false } &&
            MessageOf(sender) is { IsSystem: false } ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void SaveFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (!_chat.IsServerMode || MessageOf(sender) is not { IsSystem: false } message) return;
        try
        {
            await _chat.SaveToFavoritesAsync(message);
            _tray.ShowHint("Избранное", "Сообщение добавлено в избранное");
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Не удалось сохранить в избранное"); }
    }

    private void Image_Click(object sender, MouseButtonEventArgs e)
    {
        if (MessageOf(sender) is { } message) OpenImage(message);
    }

    private void ImageOpen_Click(object sender, RoutedEventArgs e)
    {
        if (MessageOf(sender) is { } message) OpenImage(message);
    }

    private void ImageSave_Click(object sender, RoutedEventArgs e)
    {
        if (MessageOf(sender) is { } message) ImageViewerWindow.SaveAs(message, this);
    }

    private void ImageCopy_Click(object sender, RoutedEventArgs e)
    {
        if (MessageOf(sender) is { } message)
        {
            ImageViewerWindow.Copy(message);
            ShowNotice("Изображение скопировано в буфер обмена.");
        }
    }

    private void ImageOpenExternal_Click(object sender, RoutedEventArgs e)
    {
        if (MessageOf(sender) is { } message) ImageViewerWindow.OpenExternal(message);
    }

    // ---- Файлы в ленте ----

    private void FileOpen_Click(object sender, RoutedEventArgs e)
    {
        if (MessageOf(sender) is { } message) FileActions.Open(message, this);
    }

    private void FileSave_Click(object sender, RoutedEventArgs e)
    {
        if (MessageOf(sender) is { } message) FileActions.SaveAs(message, this);
    }

    private void FileShowInFolder_Click(object sender, RoutedEventArgs e)
    {
        if (MessageOf(sender) is { } message) FileActions.ShowInFolder(message, this);
    }

    private void OpenImage(ChatMessage message)
    {
        var sender = message.IsOutgoing ? "Вы" : _current?.Title ?? "";
        new ImageViewerWindow(message, sender) { Owner = this }.Show();
    }

    // ---- Ответ, правка, удаление ----

    private void StartReply(ChatMessage message)
    {
        CancelCompose();
        _replyTo = message;
        ComposeTitle.Text = $"↩ Ответ · {(message.IsOutgoing ? ChatService.MyReplyAuthor : _current?.Title)}";
        ComposeText.Text = message.QuoteText;
        ComposeBar.Visibility = Visibility.Visible;
        InputBox.Focus();
    }

    private void StartEdit(ChatMessage message)
    {
        CancelCompose();
        _editing = message;
        _draftBeforeEdit = InputBox.Text;
        ComposeTitle.Text = message.IsFile || message.IsImage ? "✎ Изменение подписи" : "✎ Редактирование";
        ComposeText.Text = message.QuoteText;
        ComposeBar.Visibility = Visibility.Visible;
        SetInputText(message.Text);
        InputBox.Focus();
    }

    /// <summary>Отправка в режиме редактирования — сохранить новый текст.</summary>
    private void FinishEdit(Contact contact, string text)
    {
        var message = _editing!;
        if (text.Length == 0 && message.Kind == MessageKind.Text)
        {
            ShowNotice("Сообщение не может быть пустым. Чтобы убрать его, нажмите на него правой кнопкой → «Удалить».");
            return;
        }
        _chat.Edit(contact, message, text);
        CancelCompose();
    }

    /// <summary>Выйти из режима ответа или редактирования (после редактирования вернуть прежний черновик).</summary>
    private void CancelCompose()
    {
        if (_editing != null)
        {
            _editing = null;
            SetInputText(_draftBeforeEdit);
            _draftBeforeEdit = "";
        }
        _replyTo = null;
        ComposeBar.Visibility = Visibility.Collapsed;
    }

    private void SetInputText(string text)
    {
        _settingInput = true;
        InputBox.Text = text;
        InputBox.CaretIndex = text.Length;
        _settingInput = false;
    }

    private void CancelCompose_Click(object sender, RoutedEventArgs e)
    {
        CancelCompose();
        InputBox.Focus();
    }

    private void ReplyMessage_Click(object sender, RoutedEventArgs e)
    {
        if (MessageOf(sender) is { CanReply: true } message) StartReply(message);
    }

    private void EditMessage_Click(object sender, RoutedEventArgs e)
    {
        if (MessageOf(sender) is { CanEdit: true } message) StartEdit(message);
    }

    private void CopyMessage_Click(object sender, RoutedEventArgs e)
    {
        if (MessageOf(sender) is not { } message) return;
        // Меню открыли на тексте с выделенным куском — копируем его, иначе весь текст.
        var target = ((sender as MenuItem)?.Parent as ContextMenu)?.PlacementTarget as TextBox;
        var text = target is { SelectionLength: > 0 } ? target.SelectedText : message.Text;
        try
        {
            Clipboard.SetText(text);
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            Log.Warn("Буфер обмена занят другой программой", ex);
        }
    }

    private void DeleteForMe_Click(object sender, RoutedEventArgs e)
    {
        if (MessageOf(sender) is not { } message || _current is not { } contact) return;
        var text = message.IsOutgoing && message.Status != MessageStatus.Queued
            ? "Удалить сообщение только у себя? У собеседника оно останется."
            : "Удалить сообщение?";
        if (MessageBox.Show(this, text, "Удаление", MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No) == MessageBoxResult.Yes)
            _chat.Delete(contact, message, forEveryone: false);
    }

    private void DeleteForAll_Click(object sender, RoutedEventArgs e)
    {
        if (MessageOf(sender) is not { CanDeleteForEveryone: true } message || _current is not { } contact) return;
        var text = message.Status == MessageStatus.Queued
            ? "Сообщение ещё не отправлено — отменить его?"
            : "Удалить сообщение и у вас, и у собеседника?" +
              (contact.IsOnline ? "" : "\n\nСобеседник не в сети — у него сообщение исчезнет, когда он появится.");
        if (MessageBox.Show(this, text, "Удаление", MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No) == MessageBoxResult.Yes)
            _chat.Delete(contact, message, forEveryone: true);
    }

    /// <summary>Клик по цитате — прокрутить к сообщению, на которое ответили.</summary>
    private void Quote_Click(object sender, MouseButtonEventArgs e)
    {
        if (MessageOf(sender) is not { ReplyToId: { } id }) return;
        e.Handled = true;
        var original = _current?.Messages.FirstOrDefault(m => m.Id == id);
        if (original == null)
        {
            ShowNotice(_current?.HasOlderMessages == true
                ? "Это сообщение выше — нажмите «Показать более ранние сообщения»."
                : "Исходное сообщение удалено.");
            return;
        }
        _window?.Reveal(original);
        MessagesList.UpdateLayout();
        (MessagesList.ItemContainerGenerator.ContainerFromItem(original) as FrameworkElement)?.BringIntoView();
    }

    private void CancelMessage_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ChatMessage message && _chat.Cancel(message))
            ShowNotice("Отправка отменена.");
    }

    private void ShowNotice(string text)
    {
        NoticeText.Text = text;
        NoticeText.Visibility = Visibility.Visible;
    }

    private static string Plural(int n, string one, string few, string many)
    {
        var mod100 = n % 100;
        var mod10 = n % 10;
        if (mod100 is >= 11 and <= 14) return many;
        return mod10 switch { 1 => one, >= 2 and <= 4 => few, _ => many };
    }

    // ---- Прочее ----

    private void Menu_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = MenuButton, Placement = PlacementMode.Bottom };
        var appearance = new MenuItem { Header = "Оформление…" };
        appearance.Click += Appearance_Click;
        menu.Items.Add(appearance);
        var settings = new MenuItem { Header = "Имя и автозапуск…" };
        settings.Click += Settings_Click;
        menu.Items.Add(settings);
        var cash = new MenuItem { Header = _settings.CashMode ? "Режим «Касса» (включён)…" : "Режим «Касса»…" };
        cash.Click += CashSettings_Click;
        menu.Items.Add(cash);
        if (_account != null)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem { Header = $"Аккаунт: {_account.Login} · {_account.ServerName}", IsEnabled = false });
            var password = new MenuItem { Header = "Сменить пароль…" };
            password.Click += async (_, _) => await ChangePasswordAsync();
            menu.Items.Add(password);
            foreach (var other in AccountStore.All().Where(a => a.Id != _account.Id))
            {
                var open = new MenuItem { Header = $"Открыть: {other.DisplayName} ({other.Login})" };
                open.Click += (_, _) => AccountLauncher.StartCopy(AccountLauncher.AccountArgument, other.Id.ToString());
                menu.Items.Add(open);
            }
            var add = new MenuItem { Header = "Добавить аккаунт…" };
            add.Click += (_, _) => AccountLauncher.StartCopy(AccountLauncher.LoginArgument);
            menu.Items.Add(add);
            var signOut = new MenuItem { Header = "Выйти из аккаунта…" };
            signOut.Click += async (_, _) => await SignOutAsync();
            menu.Items.Add(signOut);
        }
        else
        {
            menu.Items.Add(new Separator());
            var signIn = new MenuItem { Header = "Войти в аккаунт…" };
            signIn.Click += (_, _) =>
            {
                // Окно входа — в новой копии; эта (без аккаунта) закрывается, чтобы не было двух «я» в сети.
                App.ReleaseInstance();
                AccountLauncher.StartCopy(AccountLauncher.LoginArgument);
                ExitApplication();
            };
            menu.Items.Add(signIn);
        }
        menu.IsOpen = true;
    }

    private async void Settings_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SettingsWindow(_settings.DisplayName, _settings.AutoStart) { Owner = this };
        dialog.ShowVersion(_updates.CurrentVersion, _updates.CanShare);
        if (dialog.ShowDialog() != true) return;

        var name = dialog.EnteredName;
        if (_account != null && _chat.Session != null && name != _settings.DisplayName)
        {
            // Имя аккаунта — на сервере: его видят коллеги на всех устройствах.
            try
            {
                await _chat.Session.Api.ChangeProfileAsync(name);
                _account.DisplayName = name;
                AccountStore.Save(_account, makeLastUsed: false);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Не удалось сменить имя: " + LoginFlow.Describe(ex), "OfficeChat");
                name = _settings.DisplayName;
            }
        }
        _settings.DisplayName = name;
        _settings.AutoStart = dialog.AutoStart;
        SettingsService.Save(_settings);
        AutoStartService.Apply(_settings.AutoStart);
        MyNameText.Text = _settings.DisplayName;
        _chat.AnnounceNow();
    }

    private void UpdateServerStatus()
    {
        if (_current?.IsFavorites == true) UpdateChatHeader();
        ServerStatusText.Visibility = Visibility.Visible;
        var connected = _chat.IsServerConnected;
        ServerStatusText.Text = connected ? "● на связи с сервером" : "○ нет связи с сервером — работаем напрямую";
        ServerStatusText.SetResourceReference(TextBlock.ForegroundProperty, connected ? "Good" : "Warn");
        ServerStatusText.ToolTip = connected
            ? $"Сервер {_account?.ServerName} ({_account?.ServerHost}): переписка синхронизируется на все ваши устройства"
            : "Сообщения уходят компьютерам напрямую; на сервер всё отправится, когда связь появится";
    }

    private async Task ChangePasswordAsync()
    {
        if (_chat.Session == null) return;
        var dialog = new ChangePasswordWindow { Owner = this };
        if (dialog.ShowDialog() != true) return;
        try
        {
            await _chat.Session.Api.ChangePasswordAsync(dialog.OldPassword, dialog.NewPassword);
            MessageBox.Show(this, "Пароль изменён. На других устройствах вводить его не нужно — они остаются в аккаунте.",
                "OfficeChat");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "Пароль не изменён: " + LoginFlow.Describe(ex), "OfficeChat");
        }
    }

    private async Task SignOutAsync()
    {
        if (_account == null) return;
        if (MessageBox.Show(this, $"Выйти из аккаунта «{_account.Login}» на этом компьютере?\n\n" +
                                  "Переписка останется на сервере и на других ваших устройствах.",
                "OfficeChat", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        await AccountLauncher.SignOutAsync(_account, _chat.Session);
        App.ReleaseInstance();
        AccountLauncher.StartCopy(AccountLauncher.LoginArgument);
        ExitApplication();
    }

    /// <summary>Сервер больше не принимает вход (вышли на другом устройстве, сбросили пароль, заблокировали).</summary>
    private void OnSessionExpired(string reason)
    {
        if (_account == null) return;
        UpdateServerStatus();
        MessageBox.Show(this, $"{reason}.\n\nПока работаем без сервера — напрямую с коллегами в сети.", "OfficeChat");
        var login = new LoginWindow(_account, allowNoAccount: false) { Owner = IsVisible ? this : null };
        login.ShowDialog();
        if (login.Account == null) return;
        // Новый ключ — начинаем заново с этим аккаунтом.
        App.ReleaseInstance();
        AccountLauncher.StartCopy(AccountLauncher.AccountArgument, login.Account.Id.ToString());
        ExitApplication();
    }

    // ---- История и управление контактами ----

    private void UpdateLoadOlder() =>
        LoadOlderButton.Visibility = _window?.HasMore == true ? Visibility.Visible : Visibility.Collapsed;

    private void LoadOlder_Click(object sender, RoutedEventArgs e)
    {
        if (_current == null) return;

        // Сохраняем позицию, чтобы после вставки сверху остаться на том же сообщении.
        var distanceFromBottom = MessagesScroll.ExtentHeight - MessagesScroll.VerticalOffset;
        _window?.ShowMore(_chat);
        MessagesScroll.UpdateLayout();
        MessagesScroll.ScrollToVerticalOffset(MessagesScroll.ExtentHeight - distanceFromBottom);
    }

    private void ClearConversation_Click(object sender, RoutedEventArgs e)
    {
        if (_current != null) ConfirmClear(_current);
    }

    private void RemoveContact_Click(object sender, RoutedEventArgs e)
    {
        if (_current != null) ConfirmRemove(_current);
    }

    // ---- Напоминания ----

    private void UpdateRemindersButton()
    {
        var count = _reminders.OverdueCount;
        RemindersBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        RemindersBadgeText.Text = count.ToString();
    }

    private void Reminders_Click(object sender, RoutedEventArgs e) => ShowReminders();

    /// <summary>Открыть доску напоминаний на месте переписки.</summary>
    public void ShowReminders()
    {
        Enter(RemindersView);
        ShowFromTray();
        RemindersView.Visibility = Visibility.Visible;
        ContactsList.SelectedItem = null;
        SuppliersList.SelectedItem = null;
        CashView.Visibility = Visibility.Collapsed;
        ChatPanel.Visibility = Visibility.Collapsed;
        RemindersView.Refresh();
    }

    // ---- Режим «Касса» ----

    private void ApplyCashMode()
    {
        var on = _settings.CashMode;
        UpdateAlertButton();
        CashNav.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        Navigate(on);
        if (on) _cash.Start();
        else
        {
            _cash.Stop();
            CashView.CloseSessions();
            _notifications.RefreshShipments([]);
            if (CashView.IsVisible) ShowReminders();
        }
        UpdateCashSidebar();
    }

    private void UpdateAlertButton()
    {
        var off = !_cash.Notifications.Enabled;
        CashAlertsButton.Content = off || _cash.QuietNow ? "\uE7EE" : "\uE7ED";
        CashAlertsButton.ToolTip = off ? "Уведомления кассы выключены. Настроить…"
            : _cash.QuietNow ? $"Тихие часы до {_cash.Notifications.QuietUntil:HH:mm}. Настроить…"
            : "Настроить уведомления кассы";
    }

    private void CashAlerts_Click(object sender, RoutedEventArgs e) =>
        new ShipmentSettingsWindow(this, _cash).ShowDialog();

    private void UpdateCashSidebar()
    {
        if (!_settings.CashMode) return;
        CashTotalText.Text = Money.Format(_cash.Total);
        var pending = _cash.Suppliers.Sum(s => s.PendingOrders.Count);
        CashBadge.Visibility = pending > 0 ? Visibility.Visible : Visibility.Collapsed;
        CashBadgeText.Text = pending.ToString();
        var peers = _cash.Peers;
        CashSyncText.Text = !_cash.IsSyncing
            ? "Только этот компьютер (код кассы не задан)"
            : peers.Count == 0
                ? "Других компьютеров кассы в сети нет — записи уйдут, когда они появятся"
                : string.Join(", ", peers.Select(p => p.Machine + (p.InSync ? " ✓" : " …"))) +
                  (peers.All(p => p.InSync) ? " — всё совпадает" : " — синхронизация…");

        // Без поиска — сам список службы (обновляется сам), с поиском — отобранные заново.
        var filter = SupplierFilter.Text.Trim();
        if (filter.Length > 0 || !ReferenceEquals(SuppliersList.ItemsSource, _cash.Suppliers))
        {
            var selected = SuppliersList.SelectedItem as Supplier;
            var source = filter.Length == 0
                ? (IList<Supplier>)_cash.Suppliers
                : _cash.Suppliers.Where(s => s.Name.Contains(filter, StringComparison.CurrentCultureIgnoreCase)).ToList();
            _openingSupplier = true;
            SuppliersList.ItemsSource = source;
            if (selected != null && source.Contains(selected)) SuppliersList.SelectedItem = selected;
            _openingSupplier = false;
        }
        // Поставщика убрали на другом компьютере — закрываем его.
        if (CashView.IsVisible && CashView.Current is { } current && !_cash.Suppliers.Contains(current)) ShowReminders();
    }

    private void SupplierFilter_TextChanged(object sender, TextChangedEventArgs e) => UpdateCashSidebar();

    private void OpenShipment(Supplier supplier, string external)
    {
        if (!_settings.CashMode || !_cash.Suppliers.Contains(supplier)) return;
        ShowFromTray();
        SupplierFilter.Clear();
        Navigate(true);
        SuppliersList.SelectedItem = supplier;
        SuppliersList.ScrollIntoView(supplier);
        CashView.ShowOrder(external);
    }

    private void SuppliersList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_openingSupplier || SuppliersList.SelectedItem is not Supplier supplier) return;
        _openingSupplier = true;
        ContactsList.SelectedItem = null;
        _openingSupplier = false;
        RemindersView.Visibility = Visibility.Collapsed;
        ChatPanel.Visibility = Visibility.Collapsed;
        if (CashView.Visibility != Visibility.Visible)
        {
            CashView.Visibility = Visibility.Visible;
            Enter(CashView);
        }
        CashView.Show(supplier);
    }

    private void AddSupplier_Click(object sender, RoutedEventArgs e)
    {
        var name = CashDialogs.Input(this, "Новый поставщик", "Название поставщика (как в накладной):", "", "Добавить", required: true);
        if (name == null) return;
        if (_cash.Suppliers.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.CurrentCultureIgnoreCase)) is { } existing &&
            MessageBox.Show(this, $"Поставщик «{existing.Name}» уже есть. Всё равно добавить ещё одного с таким названием?",
                "Касса", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            SuppliersList.SelectedItem = existing;
            return;
        }
        SupplierFilter.Text = "";
        SuppliersList.SelectedItem = _cash.AddSupplier(name);
    }

    private void CashSettings_Click(object sender, RoutedEventArgs e)
    {
        var status = _cash.IsSyncing ? $"Сейчас: {CashSyncText.Text}" : "";
        if (CashDialogs.Settings(this, _settings.CashMode, _settings.CashCode, status) is not { } result) return;
        _settings.CashMode = result.Enabled;
        _settings.CashCode = result.Code;
        SettingsService.Save(_settings);
        ApplyCashMode();
    }

    private void RemindAbout_Click(object sender, RoutedEventArgs e)
    {
        if (MessageOf(sender) is not { } message) return;
        var author = message.IsOutgoing ? "" : message.ShowSender ? message.SenderName : _current?.Title ?? "";
        RemindersView.Create(author.Length > 0 ? $"{author}: {message.PreviewText}" : message.PreviewText);
    }

    /// <summary>Коллега прислал напоминание — сообщаем уведомлением от его имени.</summary>
    private void OnReminderReceived(Reminder reminder)
    {
        if (_chat.FindContact(reminder.CreatorId) is not { } sender) return;
        _notifications.Show(sender, new ChatMessage
        {
            Id = Guid.NewGuid(),
            IsOutgoing = false,
            Text = $"⏰ Новое напоминание: {reminder.Text}" +
                   (reminder.DueAt is { } due ? $" ({Reminder.FormatTime(due)})" : ""),
            Timestamp = DateTime.Now,
            Kind = MessageKind.Service,
            IsQuiet = reminder.Importance <= 2,
        });
    }

    // ---- Группы ----

    private void CreateGroup_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new GroupWindow(null, _chat.People, _chat.IsPeerOnline, _chat.MyId) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        OpenConversation(_chat.CreateGroup(dialog.EnteredName, dialog.SelectedPeople));
    }

    private void GroupMembers_Click(object sender, RoutedEventArgs e)
    {
        if (_current is { IsGroup: true } contact) EditGroup(contact);
    }

    private void EditGroup(Contact contact)
    {
        var dialog = new GroupWindow(contact.Group, _chat.People, _chat.IsPeerOnline, _chat.MyId) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        _chat.RenameGroup(contact, dialog.EnteredName);
        _chat.AddGroupMembers(contact, dialog.SelectedPeople);
    }

    private void LeaveGroup_Click(object sender, RoutedEventArgs e)
    {
        if (_current is { IsGroup: true } contact) ConfirmLeave(contact);
    }

    private void ConfirmLeave(Contact contact)
    {
        var text = $"Выйти из группы «{contact.Title}»?\n\nПереписка группы удалится с этого компьютера. " +
                   "Вернуться можно, если кто-то из участников добавит вас снова.";
        if (MessageBox.Show(this, text, "Выход из группы", MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No) == MessageBoxResult.Yes)
            _chat.LeaveGroup(contact);
    }

    private void ContactsList_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var contact = (e.OriginalSource as FrameworkElement)?.DataContext as Contact;
        if (contact == null || contact.IsEveryone || contact.IsFavorites)
        {
            e.Handled = true;
            return;
        }
        var pin = new MenuItem { Header = contact.IsPinned ? "Открепить" : "📌 Закрепить" };
        pin.Click += (_, _) => _chat.SetPinned(contact, !contact.IsPinned);
        if (contact.IsGroup)
        {
            var members = new MenuItem { Header = "Участники…" };
            members.Click += (_, _) => EditGroup(contact);
            var groupMute = new MenuItem { Header = contact.IsMuted ? "Включить уведомления" : "Выключить уведомления" };
            groupMute.Click += (_, _) => _chat.SetMuted(contact, !contact.IsMuted);
            var groupClear = new MenuItem { Header = "Очистить переписку", IsEnabled = contact.Messages.Count > 0 };
            groupClear.Click += (_, _) => ConfirmClear(contact);
            var leave = new MenuItem { Header = "Выйти из группы" };
            leave.Click += (_, _) => ConfirmLeave(contact);
            ContactsList.ContextMenu = new ContextMenu { Items = { pin, members, groupMute, new Separator(), groupClear, leave } };
            return;
        }

        var mute = new MenuItem { Header = contact.IsMuted ? "Включить уведомления" : "Выключить уведомления" };
        mute.Click += (_, _) => _chat.SetMuted(contact, !contact.IsMuted);

        var clear = new MenuItem { Header = "Очистить переписку", IsEnabled = contact.Messages.Count > 0 };
        clear.Click += (_, _) => ConfirmClear(contact);

        var remove = new MenuItem
        {
            Header = "Удалить из списка",
            IsEnabled = contact.CanRemove,
            ToolTip = contact.CanRemove ? null : "Можно удалить только того, кто не в сети",
        };
        ToolTipService.SetShowOnDisabled(remove, true);
        remove.Click += (_, _) => ConfirmRemove(contact);

        ContactsList.ContextMenu = new ContextMenu { Items = { pin, mute, new Separator(), clear, remove } };
    }

    private void ConfirmClear(Contact contact)
    {
        var hasQueued = contact.Messages.Any(m => m.CanCancel);
        var text = (contact.IsGroup
                       ? $"Удалить всю переписку группы «{contact.Title}» на этом компьютере?"
                       : $"Удалить всю переписку с «{contact.Title}» на этом компьютере?") +
                   (hasQueued ? "\n\nНеотправленные сообщения тоже будут отменены." : "") +
                   (contact.IsGroup ? "\n\nУ остальных участников переписка останется." : "\n\nУ собеседника переписка останется.");
        if (MessageBox.Show(this, text, "Очистить переписку", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
            _chat.ClearConversation(contact);
    }

    private void ConfirmRemove(Contact contact)
    {
        if (!contact.CanRemove) return;
        var text = $"Убрать «{contact.Title}» из списка вместе со всей перепиской?\n\n" +
                   "Если этот компьютер снова появится в сети, он вернётся в список.";
        if (MessageBox.Show(this, text, "Удалить из списка", MessageBoxButton.YesNo,
                MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
            _chat.RemoveContact(contact);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_exiting) return;

        // Крестик не закрывает программу, а убирает её в трей — сообщения продолжают приходить.
        e.Cancel = true;
        Hide();
        if (!_trayHintShown)
        {
            _trayHintShown = true;
            _tray.ShowHint("OfficeChat работает в фоне",
                "Новые сообщения всплывут справа внизу. Чтобы выйти, нажмите на значок правой кнопкой → «Выход».");
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        foreach (var item in _timelines) item.Page.Dispose();
        _updates.Dispose();
        _reminders.Dispose();
        _cash.Dispose();
        CashView.CloseSessions();
        _games.LeaveAll();
        _games.Dispose();
        _notifications.CloseAll();
        _chat.Dispose();
        _tray.Dispose();
        base.OnClosed(e);
        Application.Current.Shutdown();
    }
}
