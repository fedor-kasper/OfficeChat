using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using OfficeChat.Models;
using OfficeChat.Services;

namespace OfficeChat.Views;

/// <summary>Касса: поставщик, новая запись (поставка, возврат, погашение) и история с балансом.</summary>
public partial class CashPanel : UserControl
{
    private Brush Green => TryFindResource("Good") as Brush ?? Brushes.Transparent;
    private Brush Red => TryFindResource("Bad") as Brush ?? Brushes.Transparent;
    private Brush Amber => TryFindResource("Warn") as Brush ?? Brushes.Transparent;
    private Brush Dark => TryFindResource("Ink") as Brush ?? Brushes.Transparent;
    private Brush Muted => TryFindResource("Soft") as Brush ?? Brushes.Transparent;
    private Brush Selected => TryFindResource("Tint") as Brush ?? Brushes.Transparent;

    private readonly System.Collections.ObjectModel.ObservableCollection<ExternalOrder> _pending = [];
    private CashService? _cash;
    private readonly Dictionary<Guid, SupplierBrowser> _browserSessions = [];
    internal ISupplierSite? ResolveSite(CashOperation link)
    {
        if (_browserSessions.TryGetValue(link.Id, out var current)) return current.Enabled ? current : null;
        var site = SupplierBrowser.Resolve(link);
        // After a restart a background login owns the same long-lived tab as a manual login.
        if (SupplierInvoices.BrowserOnly(link.Name) && site is SupplierBrowser session)
            _browserSessions.Add(link.Id, session);
        return site;
    }

    internal void CloseSessions()
    {
        foreach (var session in _browserSessions.Values) session.Dispose();
        _browserSessions.Clear();
    }
    private Supplier? _supplier;
    private CashKind _kind = CashKind.Delivery;
    private ExternalOrder[] _invoices = [];
    private ExternalOrder? _invoice;
    private bool _changingInvoice, _manual;

    public CashPanel()
    {
        InitializeComponent();
        PendingList.ItemsSource = _pending;
        foreach (var box in new[] { DueBox, PaidBox, AmountBox, CommentBox })
        {
            if (box != CommentBox) box.TextChanged += (_, _) => UpdatePreview();
            box.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) Record();
            };
        }
        SelectTab(CashKind.Delivery);
    }

    public void Attach(CashService cash)
    {
        _cash = cash;
        cash.NotificationSettingsChanged += UpdateAlertButton;
        cash.Changed += () =>
        {
            foreach (var id in _browserSessions.Keys.Where(id => !cash.Suppliers.Any(s => s.Link?.Id == id)).ToList())
                if (_browserSessions.Remove(id, out var session)) session.Unlink();
            if (_supplier != null && IsVisible) Refresh();
        };
    }

    /// <summary>Показать поставщика (и сразу — в поле суммы).</summary>
    public void Show(Supplier supplier)
    {
        if (_supplier != supplier)
        {
            _invoices = [];
            ClearForm();
            _pending.Clear();
            ForumOrdersBox.IsExpanded = false;
            SitePaymentsBox.IsExpanded = false;
            if (History.Template.FindName("PanelScroll", History) is ScrollViewer scroll)
                scroll.ScrollToTop();
        }
        _supplier = supplier;
        SelectTab(_kind);
        ManualToggle.IsChecked = _cash?.ManualEntry(supplier) == true;
        ManualForm.Visibility = ManualToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        Refresh();
        if (supplier.PendingOrders.Count == 0 && ManualToggle.IsChecked == true) FocusAmount();
    }

    public void ShowOrder(string external)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var order = _pending.FirstOrDefault(o => o.External == external);
            if (order != null && PendingList.ItemContainerGenerator.ContainerFromItem(order) is FrameworkElement card)
                card.BringIntoView();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void ManualToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_cash == null || _supplier == null) return;
        var enabled = ManualToggle.IsChecked == true;
        _cash.SetManualEntry(_supplier, enabled);
        ManualForm.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        if (enabled) { RefreshInvoices(); FocusAmount(); }
    }

    public Supplier? Current => _supplier;

    private void UpdateAlertButton()
    {
        if (_supplier == null || _cash == null) return;
        AlertsButton.Content = !_cash.NotificationsEnabled(_supplier) ? "Уведомления · выкл."
            : _cash.QuietNow ? "Уведомления · тихие часы"
            : !_cash.Notifications.For(_supplier.Id).Sound ? "Уведомления · без звука" : "Уведомления";
    }

    private void Alerts_Click(object sender, RoutedEventArgs e)
    {
        if (_cash != null && _supplier != null)
            new ShipmentSettingsWindow(Window.GetWindow(this)!, _cash, _supplier).ShowDialog();
    }

    /// <summary>Поставщика убрали из списка — показать доску напоминаний.</summary>
    public event Action? Closed;

    private void Refresh()
    {
        if (_supplier is not { } s) return;
        UpdateAlertButton();
        NameText.Text = s.Name;
        BalanceText.Text = s.BalanceText;
        BalanceText.Foreground = s.Balance switch { > 0 => Green, < 0 => Red, _ => Dark };
        BalanceHint.Text = s.Balance switch
        {
            > 0 => $"Поставщик должен нам {s.BalanceText} — излишки и возвраты",
            < 0 => $"Мы должны поставщику {Money.Format(-s.Balance)}",
            _ => "Баланс нулевой",
        };
        RemoveButton.Visibility = s.CanRemove ? Visibility.Visible : Visibility.Collapsed;
        SiteBox.Visibility = s.Link != null ? Visibility.Visible : Visibility.Collapsed;
        if (s.Link is { } link)
        {
            BrowserLogin.Visibility = SupplierInvoices.BrowserOnly(link.Name) || link.Name == AutorusSite.Id ? Visibility.Visible : Visibility.Collapsed;
            SiteTitle.Text = !s.SiteLoaded ? "Ждём данные сайта"
                : s.PendingOrders.Count > 0 ? $"К оплате · {s.PendingOrders.Count} на {Money.Format(s.PendingOrders.Sum(o => o.ToPay))}"
                : "Нет заказов к оплате";
            ForumOrdersBox.Visibility = link.Name == ForumAutoSite.Id && s.SiteLoaded ? Visibility.Visible : Visibility.Collapsed;
            var ready = s.ActiveForumOrders.Where(o => o.ForumStatus == 90).ToList();
            ForumOrdersBox.Header = $"Текущие · {s.ActiveForumOrders.Count}     Готовы · {ready.Count} на {Money.Format(ready.Sum(o => o.Sum))}";
            ForumOrdersList.ItemsSource = s.ActiveForumOrders;
            SiteStatusText.Text = $"{SupplierSites.Title(link.Name)} · учёт с {link.Since?.LocalDateTime:dd.MM.yyyy}" +
                                  (s.SiteStatus.Length > 0 ? " · " + s.SiteStatus : "");
            SiteBalanceText.Text = s.SiteBalance is long value
                ? Money.FormatSigned(value) + (s.SiteBalanceStale ? " (старый)" : "") : "—";
            SiteBalanceText.ToolTip = s.SiteBalanceText;
            if (link.Name is ForumAutoSite.Id or SupplierInvoices.EuroAuto && s.SiteBalance != null)
                SiteStatusText.Text += " · " + s.SiteBalanceSource;
            LocalBalanceText.Text = Money.FormatSigned(s.Balance);
            var difference = s.SiteBalanceStale ? null : s.SiteBalance - s.Balance;
            DifferenceText.Text = difference switch { null => "—", 0 => "Совпадает", long d => Money.FormatSigned(d) };
            DifferenceText.Foreground = difference switch { null => Muted, 0 => Green, _ => Amber };
            SitePaymentsList.ItemsSource = s.SitePayments;
            SitePaymentsBox.Visibility = link.Name == FavoritSite.Id ? Visibility.Visible : Visibility.Collapsed;
            SitePaymentsBox.Header = $"Оплаты на сайте для сверки: {s.SitePayments.Count} (не добавляются повторно в кассу)";
            SyncPending(s.PendingOrders);
        }

        RefreshInvoices();
        if (!SameHistory(s.Entries))
            HistoryRows.Collection = s.Entries.AsEnumerable().Reverse().ToArray();
        EmptyText.Visibility = s.Entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdatePreview();
    }

    private void SyncPending(List<ExternalOrder> orders)
    {
        // Сохраняем поля с введёнными суммами при фоновой синхронизации.
        if (_pending.SequenceEqual(orders)) return;
        var remaining = orders.ToHashSet();
        for (int i = _pending.Count - 1; i >= 0; i--)
            if (!remaining.Contains(_pending[i])) _pending.RemoveAt(i);
        for (int i = 0; i < orders.Count; i++)
        {
            if (i == _pending.Count) _pending.Add(orders[i]);
            else if (_pending[i] != orders[i])
            {
                var index = _pending.IndexOf(orders[i]);
                if (index < 0) _pending.Insert(i, orders[i]);
                else _pending.Move(index, i);
            }
        }
    }

    // Синхронизация пересчитывает CashEntry даже у других поставщиков.
    // Не сбрасываем прокрутку и карточки, если операции и результат расчёта те же.
    private bool SameHistory(List<CashEntry> entries)
    {
        if (HistoryRows.Collection is not CashEntry[] rows || rows.Length != entries.Count) return false;
        for (int i = 0; i < rows.Length; i++)
        {
            var old = rows[i];
            var current = entries[entries.Count - 1 - i];
            if (old.Operation.Id != current.Operation.Id || old.Cancellation?.Id != current.Cancellation?.Id ||
                old.IsDuplicate != current.IsDuplicate || old.Delta != current.Delta ||
                old.BalanceAfter != current.BalanceAfter) return false;
        }
        return true;
    }

    private void RefreshInvoices()
    {
        var choices = _supplier?.PendingOrders.Where(CashService.IsShipment).ToArray() ?? [];
        InvoiceChoice.Visibility = choices.Length > 0 && _kind == CashKind.Delivery ? Visibility.Visible : Visibility.Collapsed;
        if (_invoice != null && !choices.Contains(_invoice))
        {
            // A second till settled the invoice or the amount changed. Never reuse its payment.
            SetInvoice(null);
            _manual = true;
        }
        if (!_manual && _invoice == null && choices.Length == 1 && _kind == CashKind.Delivery &&
            DueBox.Text.Length == 0 && PaidBox.Text.Length == 0 && CommentBox.Text.Length == 0)
            SetInvoice(choices[0]);
        _changingInvoice = true;
        if (!_invoices.SequenceEqual(choices) || InvoiceChoice.ItemsSource == null)
        {
            _invoices = choices;
            InvoiceChoice.ItemsSource = new[] { "Ввести другую накладную вручную" }.Concat(choices.Select(o => o.Summary)).ToArray();
        }
        InvoiceChoice.SelectedIndex = _invoice == null ? 0 : Array.IndexOf(choices, _invoice) + 1;
        _changingInvoice = false;
    }

    private void InvoiceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_changingInvoice || InvoiceChoice.SelectedIndex < 0) return;
        _manual = InvoiceChoice.SelectedIndex == 0;
        SetInvoice(_manual ? null : _invoices[InvoiceChoice.SelectedIndex - 1]);
        FocusAmount();
    }

    private void SetInvoice(ExternalOrder? invoice)
    {
        _invoice = invoice;
        DueBox.IsReadOnly = invoice != null;
        DueBox.Text = invoice == null ? "" : Money.FormatInput(invoice.Sum);
        PaidBox.Text = PaymentBox.SelectedIndex == 1 && invoice != null ? Money.FormatInput(invoice.ToPay) : "";
    }

    private void FocusAmount() => Dispatcher.BeginInvoke(() => (_kind != CashKind.Delivery ? AmountBox : _invoice == null ? DueBox : PaidBox).Focus(),
        System.Windows.Threading.DispatcherPriority.Input);

    // ---- Вид записи ----

    private void Tab_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is string tag && Enum.TryParse<CashKind>(tag, out var kind)) SelectTab(kind);
    }

    private void SelectTab(CashKind kind)
    {
        _kind = kind;
        foreach (var (tab, tabKind) in new[] { (DeliveryTab, CashKind.Delivery), (ReturnTab, CashKind.Return), (PayoutTab, CashKind.Payout) })
        {
            tab.Background = kind == tabKind ? Selected : Brushes.Transparent;
            tab.FontWeight = kind == tabKind ? FontWeights.SemiBold : FontWeights.Normal;
        }
        DeliveryFields.Visibility = kind == CashKind.Delivery ? Visibility.Visible : Visibility.Collapsed;
        RefreshInvoices();
        AmountFields.Visibility = kind != CashKind.Delivery ? Visibility.Visible : Visibility.Collapsed;
        AmountLabel.Text = kind == CashKind.Return ? "Возврат на сумму, ₽" : "Сумма, ₽";
        TabHint.Text = kind switch
        {
            CashKind.Delivery => "Сколько по накладной и сколько дали водителю. Разница (округление) ляжет на баланс поставщика; " +
                                 "если дали меньше — спишется с баланса.",
            CashKind.Return => "Вернули товар — эти деньги поставщик должен нам: сумма прибавится к балансу.",
            _ => "Поставщик вернул деньги с баланса или учёл их в накладной — сумма спишется с баланса.",
        };
        UpdatePreview();
        if (ManualForm.IsVisible) FocusAmount();
    }

    private void RoundUp_Click(object sender, RoutedEventArgs e)
    {
        if (PaymentBox.SelectedIndex == 1) return;
        if ((sender as Button)?.Tag is not string tag || !long.TryParse(tag, out var step)) return;
        if (Money.Parse(DueBox.Text) is not { } due) return;
        var amount = _invoice?.ToPay ?? due;
        PaidBox.Text = Money.FormatInput((amount + step - 1) / step * step);
        PaidBox.Focus();
    }

    /// <summary>Что получится: «На баланс: +27,66 ₽ → будет 127,66 ₽».</summary>
    private void UpdatePreview()
    {
        if (RecordButton == null) return; // ещё строится разметка
        var delta = Delta(out var error);
        RecordButton.IsEnabled = _supplier != null && delta != null;
        if (delta is not { } d || _supplier == null)
        {
            PreviewText.Text = error;
            PreviewText.Foreground = error.Length > 0 ? Red : Muted;
            return;
        }
        var what = d switch { > 0 => "На баланс", < 0 => "С баланса", _ => "Баланс не меняется" };
        PreviewText.Text = d == 0 ? what : $"{what}: {Money.FormatSigned(d)} → будет {Money.Format(_supplier.Balance + d)}";
        PreviewText.Foreground = d >= 0 ? Green : Amber;
    }

    /// <summary>Изменение баланса по введённому (null — ввели не всё или с ошибкой, error — что не так).</summary>
    private long? Delta(out string error)
    {
        error = "";
        if (_kind == CashKind.Delivery)
        {
            var due = Money.Parse(DueBox.Text);
            var paid = Money.Parse(PaidBox.Text);
            if (!string.IsNullOrWhiteSpace(DueBox.Text) && due == null) error = "Сумма по накладной — число, например 672,34";
            else if (!string.IsNullOrWhiteSpace(PaidBox.Text) && paid == null) error = "Выдано — число, например 700";
            return due is { } dueValue && paid is { } paidValue ? paidValue - dueValue : null;
        }
        var amount = Money.Parse(AmountBox.Text);
        if (!string.IsNullOrWhiteSpace(AmountBox.Text) && (amount == null || amount == 0)) error = "Сумма — число больше нуля";
        return amount is > 0 ? (_kind == CashKind.Return ? amount : -amount) : null;
    }

    private void Record_Click(object sender, RoutedEventArgs e) => Record();

    private void Record()
    {
        if (_cash == null || _supplier == null || Delta(out _) == null) return;
        var comment = CommentBox.Text ?? "";
        switch (_kind)
        {
            case CashKind.Delivery:
                if (_invoice != null)
                {
                    if (!_supplier.PendingOrders.Contains(_invoice)) { Refresh(); return; }
                    comment = $"№{_invoice.Number} от {_invoice.DateText} {comment}".TrimEnd();
                }
                _cash.RecordDelivery(_supplier, Money.Parse(DueBox.Text)!.Value, Money.Parse(PaidBox.Text)!.Value, comment,
                    external: _invoice?.External ?? "",
                    paymentMethod: PaymentBox.SelectedIndex == 1 ? CashPaymentMethod.Card : CashPaymentMethod.Cash);
                break;
            case CashKind.Return:
                _cash.RecordReturn(_supplier, Money.Parse(AmountBox.Text)!.Value, comment);
                break;
            default:
                _cash.RecordPayout(_supplier, Money.Parse(AmountBox.Text)!.Value, comment);
                break;
        }
        ClearForm();
        Refresh();
        FocusAmount();
    }

    private void ClearForm()
    {
        _manual = false;
        SetInvoice(null);
        DueBox.Text = PaidBox.Text = AmountBox.Text = CommentBox.Text = "";
        PaymentBox.SelectedIndex = 0;
    }

    private void Payment_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (RoundingPanel == null || PaymentBox == null) return;
        RoundingPanel.Visibility = PaymentBox.SelectedIndex == 1 ? Visibility.Collapsed : Visibility.Visible;
        if (PaymentBox.SelectedIndex == 1 && Money.Parse(DueBox.Text) is { } due)
            PaidBox.Text = Money.FormatInput(_invoice?.ToPay ?? due);
    }

    // ---- Заказы с сайта ----

    // Карточка заказа: поле «Выдано водителю» и подсказка рядом с кнопкой (по Tag в той же строке).
    private static (TextBox? Box, TextBlock? Preview) OrderInputs(object sender) =>
        (sender as FrameworkElement)?.Parent is Panel row
            ? (row.Children.OfType<TextBox>().FirstOrDefault(), row.Children.OfType<TextBlock>().FirstOrDefault(t => Equals(t.Tag, "preview")))
            : (null, null);

    private void OrderPaid_TextChanged(object sender, TextChangedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ExternalOrder order || OrderInputs(sender) is not ({ } box, { } preview)) return;
        var paid = Money.Parse(box.Text);
        var delta = paid - order.Sum;
        preview.Text = string.IsNullOrWhiteSpace(box.Text) ? ""
            : delta is not { } d ? "сумма — число, например 15 900"
            : d > 0 ? $"на баланс {Money.FormatSigned(d)}"
            : d < 0 ? $"с баланса {Money.FormatSigned(d)}"
            : "без сдачи";
        preview.Foreground = delta is null ? Red : delta >= 0 ? Green : Amber;
    }

    private void OrderPaid_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) RecordOrder(sender);
    }

    private void OrderRecord_Click(object sender, RoutedEventArgs e) => RecordOrder(sender);

    private void OrderPayment_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ComboBox { SelectedIndex: 1, DataContext: ExternalOrder order } &&
            OrderInputs(sender).Box is { } box)
            box.Text = Money.FormatInput(order.ToPay);
    }

    /// <summary>Записать оплату заказа с сайта: по накладной — сумма заказа, выдано — что ввели в карточке.</summary>
    private void RecordOrder(object sender)
    {
        if (_cash == null || _supplier == null || (sender as FrameworkElement)?.DataContext is not ExternalOrder order ||
            OrderInputs(sender) is not ({ } box, var preview)) return;
        if (Money.Parse(box.Text) is not { } paid)
        {
            if (preview != null)
            {
                preview.Text = "введите точную сумму оплаты";
                preview.Foreground = Red;
            }
            box.Focus();
            return;
        }
        var method = (sender as FrameworkElement)?.Parent is Panel row &&
                     row.Children.OfType<ComboBox>().FirstOrDefault()?.SelectedIndex == 1
            ? CashPaymentMethod.Card : CashPaymentMethod.Cash;
        _cash.RecordDelivery(_supplier, order.Sum, paid, $"Заказ №{order.Number} от {order.DateText}", order.External, method);
        Refresh();
    }

    private void SkipOrder_Click(object sender, RoutedEventArgs e)
    {
        if (_cash == null || _supplier == null || (sender as FrameworkElement)?.DataContext is not ExternalOrder order) return;
        var reason = CashDialogs.Input(Window.GetWindow(this), "Заказ не оплачиваем",
            $"Заказ №{order.Number} от {order.DateText} на {order.SumText} уберётся из ожидающих оплаты (в истории останется запись). Почему?",
            "", "Убрать", required: true);
        if (reason == null) return;
        _cash.SkipOrder(_supplier, order, reason);
        Refresh();
    }

    private async void RefreshSite_Click(object sender, RoutedEventArgs e)
    {
        if (_cash == null || _supplier == null) return;
        RefreshSiteButton.IsEnabled = false;
        SiteStatusText.Text = "Загружаем заказы с сайта…";
        try
        {
            await _cash.RefreshFromPanelAsync(_supplier);
        }
        finally
        {
            RefreshSiteButton.IsEnabled = true;
            Refresh();
        }
    }

    /// <summary>Отладочный отчёт о сайте: zip в папке журналов — показать его в Проводнике.</summary>
    private async void DebugSite_Click(object sender, RoutedEventArgs e)
    {
        if (_cash == null || _supplier == null) return;
        var owner = Window.GetWindow(this)!;
        DebugSiteButton.IsEnabled = RefreshSiteButton.IsEnabled = false;
        SiteStatusText.Text = "Собираем отладочный отчёт: заходим на сайт…";
        string path;
        try
        {
            path = await _cash.DebugSiteAsync(_supplier);
        }
        catch (Exception ex)
        {
            Log.Error("Не удалось сохранить отладочный отчёт", ex);
            MessageBox.Show(owner, "Не удалось сохранить отладочный отчёт: " + ex.Message, "Касса", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        finally
        {
            DebugSiteButton.IsEnabled = RefreshSiteButton.IsEnabled = true;
            Refresh();
        }
        MessageBox.Show(owner, $"Отладочный отчёт сохранён:\n{path}\n\nПришлите этот файл разработчику. " +
                               "В нём страницы сайта (заказы и возвраты) и ход разбора; пароля в нём нет.", "Касса",
            MessageBoxButton.OK, MessageBoxImage.Information);
        FileActions.ShowInFolder(new ChatMessage { Id = Guid.NewGuid(), IsOutgoing = false, Text = "", Timestamp = DateTime.Now, FilePath = path }, owner);
    }

    private async void BrowserLogin_Click(object sender, RoutedEventArgs e)
    {
        if (_cash == null || _supplier?.Link is not { } link) return;
        var supplier = _supplier;
        var browser = new SupplierBrowser(link);
        if (!browser.Connect(Window.GetWindow(this))) return;
        if (supplier.Link != link || !_cash.Suppliers.Contains(supplier)) { browser.Dispose(); return; }
        if (SupplierInvoices.BrowserOnly(link.Name))
        {
            if (_browserSessions.Remove(link.Id, out var old)) old.Dispose();
            if (browser.Connected) _browserSessions.Add(link.Id, browser);
            await _cash.RefreshConnectedSiteAsync(supplier);
            return;
        }
        await _cash.RefreshSitesAsync();
    }

    private void Site_Click(object sender, RoutedEventArgs e)
    {
        if (_cash == null || _supplier == null) return;
        var link = _supplier.Link;
        if (CashDialogs.SiteLink(Window.GetWindow(this), link?.Login ?? "", link != null, link?.Since?.LocalDateTime ?? DateTime.Today,
                link?.Name ?? ForumAutoSite.Id, link?.ForumLogin ?? "")
            is not { } result) return;
        if (result.Login.Length == 0)
        {
            _cash.Link(_supplier, "", "", DateTime.Today);
        }
        else
        {
            if (result.StartBalance is { } balance)
                _cash.SetBalance(_supplier, balance, $"Начальный баланс на {result.Since:dd.MM.yyyy} (подключение сайта)");
            var password = SupplierInvoices.BrowserOnly(result.SiteId) ? "" : result.Password.Length > 0 ? result.Password : _cash.PasswordOf(_supplier) ?? "";
            _cash.Link(_supplier, result.Login, password, result.Since, result.SiteId, result.ForumLogin, result.ForumPassword);
            if (SupplierInvoices.BrowserOnly(result.SiteId)) BrowserLogin_Click(sender, e);
        }
        Refresh();
    }

    private void Correction_Click(object sender, RoutedEventArgs e)
    {
        if (_cash == null || _supplier == null) return;
        if (CashDialogs.Correction(Window.GetWindow(this), _supplier.Name, _supplier.Balance) is not { } result) return;
        _cash.SetBalance(_supplier, result.Balance, result.Reason);
        Refresh();
    }

    // ---- Действия ----

    private void CancelEntry_Click(object sender, RoutedEventArgs e)
    {
        if (_cash == null || (sender as FrameworkElement)?.DataContext is not CashEntry entry) return;
        var what = entry.Operation.Kind == CashKind.OrderSkipped ? entry.Comment : $"{entry.Title}: {entry.Details} ({entry.DeltaText})";
        var reason = CashDialogs.Input(Window.GetWindow(this), "Отменить запись",
            $"{what}.\nЗапись останется в истории зачёркнутой. Почему отменяете?",
            "", "Отменить запись", required: true);
        if (reason == null) return;
        _cash.Cancel(entry, reason);
        Refresh();
    }

    private void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (_cash == null || _supplier == null) return;
        var name = CashDialogs.Input(Window.GetWindow(this), "Переименовать поставщика", "Название поставщика:", _supplier.Name,
            "Сохранить", required: true);
        if (name == null) return;
        _cash.Rename(_supplier, name);
        Refresh();
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (_cash == null || _supplier == null) return;
        if (MessageBox.Show(Window.GetWindow(this)!, $"Убрать «{_supplier.Name}» из списка поставщиков?", "Касса",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (!_cash.Remove(_supplier)) return;
        _supplier = null;
        Closed?.Invoke();
    }
}
