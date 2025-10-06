using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ModernMessenger
{
    public partial class MainWindow : Window
    {
        private ObservableCollection<MessageModel> messages;
        private ObservableCollection<UserModel> users;
        private ObservableCollection<MessageModel> pinnedMessages;
        private bool isConnected = false;
        private bool isServerRunning = false;
        private TcpClient client;
        private NetworkStream stream;
        private StreamReader reader;
        private StreamWriter writer;
        private TcpListener server;
        private CancellationTokenSource cancellationTokenSource;
        private DispatcherTimer voiceRecordTimer;
        private int voiceRecordSeconds = 0;

        public MainWindow()
        {
            InitializeComponent();
            InitializeApp();
        }

        private void InitializeApp()
        {
            messages = new ObservableCollection<MessageModel>();
            users = new ObservableCollection<UserModel>();
            pinnedMessages = new ObservableCollection<MessageModel>();

            messagesContainer.ItemsSource = messages;
            usersList.ItemsSource = users;

            InitializeRightPanel();
            cancellationTokenSource = new CancellationTokenSource();

            // Таймер для записи голосовых сообщений
            voiceRecordTimer = new DispatcherTimer();
            voiceRecordTimer.Interval = TimeSpan.FromSeconds(1);
            voiceRecordTimer.Tick += VoiceRecordTimer_Tick;

            UpdateConnectionButtons();
        }

        private void VoiceRecordTimer_Tick(object sender, EventArgs e)
        {
            voiceRecordSeconds++;
            // В реальном приложении здесь была бы индикация записи
        }

        private void UpdateConnectionButtons()
        {
            Dispatcher.Invoke(() =>
            {
                if (isServerRunning)
                {
                    btnStartServer.Content = "🛑 Остановить сервер";
                    btnStartServer.Background = new SolidColorBrush(Colors.Red);
                    btnConnect.IsEnabled = false;
                    txtServerIP.IsEnabled = false;
                    txtPort.IsEnabled = false;
                }
                else if (isConnected && !isServerRunning)
                {
                    btnStartServer.Content = "🚀 Запустить сервер";
                    btnStartServer.Background = (Brush)Resources["MainGradient"];
                    btnConnect.Content = "🔌 Отключиться";
                    btnConnect.Background = new SolidColorBrush(Colors.Orange);
                }
                else
                {
                    btnStartServer.Content = "🚀 Запустить сервер";
                    btnStartServer.Background = (Brush)Resources["MainGradient"];
                    btnConnect.Content = "🔗 Подключиться";
                    btnConnect.Background = (Brush)Resources["MainGradient"];
                    btnConnect.IsEnabled = true;
                    txtServerIP.IsEnabled = true;
                    txtPort.IsEnabled = true;
                }
            });
        }

        #region Логика сервера и подключения
        private async void btnStartServer_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (isServerRunning)
                {
                    await StopServerAsync();
                    return;
                }

                if (string.IsNullOrWhiteSpace(txtUsername.Text) || txtUsername.Text == "Введите имя")
                {
                    ShowErrorMessage("Введите имя пользователя");
                    return;
                }

                int port = int.Parse(txtPort.Text);

                server = new TcpListener(IPAddress.Any, port);
                server.Start();

                isServerRunning = true;
                isConnected = true;

                UpdateStatus("🟢 Сервер запущен", Colors.Green);
                statusPanel.Visibility = Visibility.Visible;

                AddSystemMessage($"Сервер запущен на порту {port}");
                AddSystemMessage("Ожидание подключений...");

                AddUser(txtUsername.Text);

                UpdateConnectionButtons();

                _ = Task.Run(async () => await ListenForClientsAsync());

            }
            catch (Exception ex)
            {
                ShowErrorMessage($"Ошибка запуска сервера: {ex.Message}");
            }
        }

        private async Task StopServerAsync()
        {
            try
            {
                cancellationTokenSource?.Cancel();
                server?.Stop();

                isServerRunning = false;
                isConnected = false;

                UpdateStatus("🔴 Сервер остановлен", Colors.Red);
                AddSystemMessage("Сервер остановлен");

                users.Clear();

                UpdateConnectionButtons();

            }
            catch (Exception ex)
            {
                ShowErrorMessage($"Ошибка остановки сервера: {ex.Message}");
            }
        }

        private async Task ListenForClientsAsync()
        {
            while (!cancellationTokenSource.Token.IsCancellationRequested && isServerRunning)
            {
                try
                {
                    var client = await server.AcceptTcpClientAsync();
                    Dispatcher.Invoke(() => AddSystemMessage("Обнаружено новое подключение..."));
                    _ = Task.Run(async () => await HandleClientAsync(client));
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (isServerRunning)
                        Dispatcher.Invoke(() => AddSystemMessage($"Ошибка подключения: {ex.Message}"));
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            NetworkStream clientStream = null;
            StreamReader clientReader = null;
            StreamWriter clientWriter = null;

            try
            {
                clientStream = client.GetStream();
                clientReader = new StreamReader(clientStream);
                clientWriter = new StreamWriter(clientStream) { AutoFlush = true };

                var userInfo = await clientReader.ReadLineAsync();
                if (userInfo?.StartsWith("USER:") == true)
                {
                    var username = userInfo.Substring(5);

                    Dispatcher.Invoke(() =>
                    {
                        AddUser(username);
                        AddSystemMessage($"{username} присоединился к чату");

                        // Отправляем информацию о всех пользователях новому клиенту
                        foreach (var user in users)
                        {
                            if (user.Username != username)
                            {
                                clientWriter.WriteLineAsync($"USER:{user.Username}");
                            }
                        }

                        // Отправляем закрепленные сообщения
                        foreach (var pinnedMsg in pinnedMessages)
                        {
                            clientWriter.WriteLineAsync($"PINNED:{pinnedMsg.Text}|{pinnedMsg.Sender}|{pinnedMsg.Time}");
                        }
                    });

                    while (client.Connected && !cancellationTokenSource.Token.IsCancellationRequested)
                    {
                        var message = await clientReader.ReadLineAsync();
                        if (message != null)
                        {
                            if (message.StartsWith("MSG:") || message.StartsWith("FILE:") || message.StartsWith("VOICE:") || message.StartsWith("PIN:"))
                            {
                                await BroadcastMessage(message);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Dispatcher.Invoke(() => AddSystemMessage($"Ошибка обработки клиента: {ex.Message}"));
            }
            finally
            {
                clientReader?.Close();
                clientWriter?.Close();
                client?.Close();
            }
        }

        private async Task BroadcastMessage(string message)
        {
            Dispatcher.Invoke(() => ProcessReceivedMessage(message));
        }

        private async void btnConnect_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (isConnected && !isServerRunning)
                {
                    await DisconnectFromServer();
                    return;
                }

                if (string.IsNullOrWhiteSpace(txtUsername.Text) || txtUsername.Text == "Введите имя")
                {
                    ShowErrorMessage("Введите имя пользователя");
                    return;
                }

                if (string.IsNullOrWhiteSpace(txtServerIP.Text))
                {
                    ShowErrorMessage("Введите IP сервера");
                    return;
                }

                string ip = txtServerIP.Text;
                int port = int.Parse(txtPort.Text);

                client = new TcpClient();
                await client.ConnectAsync(ip, port);
                stream = client.GetStream();
                reader = new StreamReader(stream);
                writer = new StreamWriter(stream) { AutoFlush = true };

                await writer.WriteLineAsync($"USER:{txtUsername.Text}");

                isConnected = true;

                UpdateStatus("🟢 Подключено к серверу", Colors.Green);
                statusPanel.Visibility = Visibility.Visible;

                AddSystemMessage($"✅ Успешно подключено к серверу {ip}:{port}");

                AddUser(txtUsername.Text);

                UpdateConnectionButtons();

                _ = Task.Run(async () => await ListenForMessagesAsync());

            }
            catch (Exception ex)
            {
                ShowErrorMessage($"❌ Ошибка подключения: {ex.Message}");
                UpdateStatus("🔴 Не подключено", Colors.Red);
            }
        }

        private async Task DisconnectFromServer()
        {
            try
            {
                await writer?.WriteLineAsync("DISCONNECT");
                client?.Close();

                isConnected = false;

                UpdateStatus("🔴 Отключено", Colors.Red);
                AddSystemMessage("Отключено от сервера");

                users.Clear();

                UpdateConnectionButtons();

            }
            catch (Exception ex)
            {
                ShowErrorMessage($"Ошибка отключения: {ex.Message}");
            }
        }

        private async Task ListenForMessagesAsync()
        {
            try
            {
                while (client?.Connected == true && isConnected)
                {
                    var message = await reader.ReadLineAsync();
                    if (message != null)
                    {
                        Dispatcher.Invoke(() => ProcessReceivedMessage(message));
                    }
                    else
                    {
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                if (isConnected)
                {
                    Dispatcher.Invoke(() =>
                    {
                        AddSystemMessage($"❌ Соединение с сервером разорвано: {ex.Message}");
                        UpdateStatus("🔴 Не подключено", Colors.Red);
                        isConnected = false;
                        UpdateConnectionButtons();
                    });
                }
            }
        }

        private void ProcessReceivedMessage(string message)
        {
            if (message.StartsWith("USER:"))
            {
                var username = message.Substring(5);
                if (!users.Any(u => u.Username == username))
                {
                    AddUser(username);
                }
            }
            else if (message.StartsWith("MSG:"))
            {
                var parts = message.Substring(4).Split('|');
                if (parts.Length >= 2)
                {
                    var receivedMessage = new MessageModel
                    {
                        Text = parts[0],
                        Sender = parts[1],
                        Time = parts.Length >= 3 ? parts[2] : DateTime.Now.ToString("HH:mm"),
                        Alignment = parts[1] == txtUsername.Text ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                        Background = parts[1] == txtUsername.Text ?
                            new LinearGradientBrush(Color.FromArgb(255, 79, 172, 254), Color.FromArgb(255, 0, 242, 254), 45) :
                            new LinearGradientBrush(Color.FromArgb(255, 168, 237, 234), Color.FromArgb(255, 254, 214, 227), 45),
                        TextColor = parts[1] == txtUsername.Text ? Brushes.White : Brushes.Black,
                        TimeColor = Brushes.Gray,
                        StatusIcon = "✓"
                    };
                    messages.Add(receivedMessage);
                    ScrollToBottom();
                }
            }
            else if (message.StartsWith("FILE:"))
            {
                var parts = message.Substring(5).Split('|');
                if (parts.Length >= 3)
                {
                    var fileType = parts[0];
                    var fileName = parts[1];
                    var sender = parts[2];

                    var fileMessage = new MessageModel
                    {
                        Text = fileType == "IMAGE" ? $"🖼️ Изображение: {fileName}" : $"📎 Файл: {fileName}",
                        Sender = sender,
                        Time = DateTime.Now.ToString("HH:mm"),
                        Alignment = sender == txtUsername.Text ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                        Background = sender == txtUsername.Text ?
                            new LinearGradientBrush(Color.FromArgb(255, 79, 172, 254), Color.FromArgb(255, 0, 242, 254), 45) :
                            new LinearGradientBrush(Color.FromArgb(255, 168, 237, 234), Color.FromArgb(255, 254, 214, 227), 45),
                        TextColor = sender == txtUsername.Text ? Brushes.White : Brushes.Black,
                        TimeColor = Brushes.Gray,
                        StatusIcon = "✓",
                        HasFile = true,
                        FileName = fileName
                    };

                    if (fileType == "IMAGE")
                    {
                        fileMessage.HasImage = true;
                        // Создаем заглушку для изображения
                        fileMessage.ImageSource = CreateImagePlaceholder();
                    }

                    messages.Add(fileMessage);
                    ScrollToBottom();
                }
            }
            else if (message.StartsWith("VOICE:"))
            {
                var parts = message.Substring(6).Split('|');
                if (parts.Length >= 2)
                {
                    var duration = parts[0];
                    var sender = parts[1];

                    var voiceMessage = new MessageModel
                    {
                        Text = $"🎤 Голосовое сообщение",
                        Sender = sender,
                        Time = DateTime.Now.ToString("HH:mm"),
                        Alignment = sender == txtUsername.Text ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                        Background = sender == txtUsername.Text ?
                            new LinearGradientBrush(Color.FromArgb(255, 79, 172, 254), Color.FromArgb(255, 0, 242, 254), 45) :
                            new LinearGradientBrush(Color.FromArgb(255, 168, 237, 234), Color.FromArgb(255, 254, 214, 227), 45),
                        TextColor = sender == txtUsername.Text ? Brushes.White : Brushes.Black,
                        TimeColor = Brushes.Gray,
                        StatusIcon = "✓",
                        HasVoice = true,
                        VoiceDuration = $"({duration} сек.)"
                    };

                    messages.Add(voiceMessage);
                    ScrollToBottom();
                }
            }
            else if (message.StartsWith("PINNED:"))
            {
                var parts = message.Substring(7).Split('|');
                if (parts.Length >= 3)
                {
                    var pinnedMessage = new MessageModel
                    {
                        Text = parts[0],
                        Sender = parts[1],
                        Time = parts[2]
                    };

                    if (!pinnedMessages.Any(p => p.Text == pinnedMessage.Text && p.Sender == pinnedMessage.Sender))
                    {
                        pinnedMessages.Add(pinnedMessage);
                    }
                }
            }
            else if (message.StartsWith("PIN:"))
            {
                var parts = message.Substring(4).Split('|');
                if (parts.Length >= 3)
                {
                    var pinnedMessage = new MessageModel
                    {
                        Text = parts[0],
                        Sender = parts[1],
                        Time = parts[2]
                    };

                    if (!pinnedMessages.Any(p => p.Text == pinnedMessage.Text && p.Sender == pinnedMessage.Sender))
                    {
                        pinnedMessages.Add(pinnedMessage);
                    }
                }
            }
        }

        private BitmapImage CreateImagePlaceholder()
        {
            // Создаем простое изображение-заглушку
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.UriSource = new Uri("pack://application:,,,/ModernMessenger;component/placeholder.png", UriKind.Absolute);
            bitmap.EndInit();
            return bitmap;
        }

        private void AddUser(string username)
        {
            if (!users.Any(u => u.Username == username))
            {
                users.Add(new UserModel
                {
                    Username = username,
                    StatusColor = Brushes.Green,
                    StatusIcon = "🟢"
                });

                UpdateOnlineCounter();
            }
        }

        private void UpdateOnlineCounter()
        {
            var onlineCount = users.Count;
            var onlineText = onlineCount == 1 ? "1 пользователь" : $"{onlineCount} пользователей";

            if (rightPanelContent.Children.Count > 0 && rightPanelContent.Children[0] is StackPanel stackPanel)
            {
                foreach (var child in stackPanel.Children)
                {
                    if (child is TextBlock textBlock && textBlock.Text.StartsWith("👥"))
                    {
                        textBlock.Text = $"👥 Онлайн: {onlineText}";
                        break;
                    }
                }
            }
        }
        #endregion

        #region Обработчики сообщений
        private async void btnSend_Click(object sender, RoutedEventArgs e)
        {
            await SendMessageAsync();
        }

        private async void txtMessage_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && !Keyboard.IsKeyDown(Key.LeftShift))
            {
                e.Handled = true;
                await SendMessageAsync();
            }
        }

        private async Task SendMessageAsync()
        {
            try
            {
                if (!isConnected)
                {
                    ShowErrorMessage("Сначала подключитесь к серверу");
                    return;
                }

                if (!string.IsNullOrWhiteSpace(txtMessage.Text))
                {
                    var messageText = txtMessage.Text;

                    var message = new MessageModel
                    {
                        Text = messageText,
                        Sender = txtUsername.Text,
                        Time = DateTime.Now.ToString("HH:mm"),
                        Alignment = HorizontalAlignment.Right,
                        Background = new LinearGradientBrush(
                            Color.FromArgb(255, 79, 172, 254),
                            Color.FromArgb(255, 0, 242, 254),
                            45),
                        TextColor = Brushes.White,
                        TimeColor = Brushes.White,
                        StatusIcon = "✓"
                    };

                    messages.Add(message);

                    if (writer != null)
                    {
                        await writer.WriteLineAsync($"MSG:{messageText}|{txtUsername.Text}|{DateTime.Now:HH:mm}");
                    }

                    txtMessage.Clear();
                    ScrollToBottom();
                }
            }
            catch (Exception ex)
            {
                ShowErrorMessage($"Ошибка отправки сообщения: {ex.Message}");
            }
        }
        #endregion

        #region Работа с правой панелью
        private void InitializeRightPanel()
        {
            rightPanelContent.Children.Clear();

            var infoStack = new StackPanel();

            var title = new TextBlock
            {
                Text = "💬 NeonChat Pro",
                Foreground = Brushes.White,
                FontWeight = FontWeights.Bold,
                FontSize = 14,
                Margin = new Thickness(0, 0, 0, 10)
            };
            infoStack.Children.Add(title);

            var version = new TextBlock
            {
                Text = "Версия 2.0",
                Foreground = Brushes.LightGray,
                FontSize = 11,
                Margin = new Thickness(0, 0, 0, 5)
            };
            infoStack.Children.Add(version);

            var features = new TextBlock
            {
                Text = "• Голосовые сообщения\n• Передача файлов\n• Emoji реакции\n• Голосовые звонки",
                Foreground = Brushes.LightGray,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10)
            };
            infoStack.Children.Add(features);

            var onlineCount = new TextBlock
            {
                Text = "👥 Онлайн: 1 пользователь",
                Foreground = Brushes.LightGreen,
                FontSize = 11
            };
            infoStack.Children.Add(onlineCount);

            rightPanelContent.Children.Add(infoStack);
        }

        private void SearchButton_Click(object sender, RoutedEventArgs e)
        {
            rightPanelContent.Children.Clear();
            rightPanelTitle.Text = "🔍 Поиск";

            var searchStack = new StackPanel();

            var searchBox = new TextBox
            {
                Style = (Style)Resources["GlassTextBox"],
                Margin = new Thickness(0, 0, 0, 10),
                Text = "Введите текст для поиска..."
            };
            searchBox.GotFocus += (s, args) => { if (searchBox.Text == "Введите текст для поиска...") searchBox.Text = ""; };
            searchBox.LostFocus += (s, args) => { if (string.IsNullOrWhiteSpace(searchBox.Text)) searchBox.Text = "Введите текст для поиска..."; };

            searchStack.Children.Add(searchBox);

            var searchBtn = new Button
            {
                Content = "Найти",
                Style = (Style)Resources["ModernButton"],
                Margin = new Thickness(0, 0, 0, 10)
            };
            searchBtn.Click += (s, args) => SearchMessages(searchBox.Text);
            searchStack.Children.Add(searchBtn);

            var results = new ListBox
            {
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Foreground = Brushes.White,
                MaxHeight = 300
            };
            searchStack.Children.Add(results);

            rightPanelContent.Children.Add(searchStack);
        }

        private void PinnedMessages_Click(object sender, RoutedEventArgs e)
        {
            rightPanelContent.Children.Clear();
            rightPanelTitle.Text = "📌 Закрепленные";

            var pinnedStack = new StackPanel();

            if (pinnedMessages.Count == 0)
            {
                var noPinsText = new TextBlock
                {
                    Text = "Закрепленных сообщений пока нет",
                    Foreground = Brushes.LightGray,
                    FontSize = 12,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 20, 0, 0)
                };
                pinnedStack.Children.Add(noPinsText);
            }
            else
            {
                foreach (var pinnedMessage in pinnedMessages)
                {
                    var pinBorder = new Border
                    {
                        Style = (Style)Resources["PinnedMessageStyle"],
                        Cursor = Cursors.Hand
                    };

                    var pinStack = new StackPanel();

                    // Заголовок с информацией о отправителе
                    var headerStack = new StackPanel { Orientation = Orientation.Horizontal };
                    headerStack.Children.Add(new TextBlock
                    {
                        Text = $"📌 {pinnedMessage.Sender}",
                        Foreground = Brushes.White,
                        FontWeight = FontWeights.Bold,
                        FontSize = 11
                    });
                    headerStack.Children.Add(new TextBlock
                    {
                        Text = $" ({pinnedMessage.Time})",
                        Foreground = Brushes.LightGray,
                        FontSize = 9,
                        Margin = new Thickness(5, 0, 0, 0)
                    });

                    pinStack.Children.Add(headerStack);

                    // Текст сообщения
                    pinStack.Children.Add(new TextBlock
                    {
                        Text = pinnedMessage.Text,
                        Foreground = Brushes.White,
                        FontSize = 11,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 3, 0, 0)
                    });

                    // Кнопка открепления
                    var unpinButton = new Button
                    {
                        Content = "❌ Открепить",
                        Style = (Style)Resources["IconButton"],
                        FontSize = 9,
                        Padding = new Thickness(5, 2, 5, 2),
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Tag = pinnedMessage
                    };
                    unpinButton.Click += UnpinMessage_Click;
                    pinStack.Children.Add(unpinButton);

                    pinBorder.Child = pinStack;
                    pinnedStack.Children.Add(pinBorder);
                }
            }

            rightPanelContent.Children.Add(pinnedStack);
        }

        private void UnpinMessage_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button?.Tag is MessageModel message)
            {
                pinnedMessages.Remove(message);
                PinnedMessages_Click(null, null);
                ShowInfoMessage("Сообщение откреплено");
            }
        }

        private void GamesButton_Click(object sender, RoutedEventArgs e)
        {
            rightPanelContent.Children.Clear();
            rightPanelTitle.Text = "🎮 Игры";

            var gamesStack = new StackPanel();

            var diceGame = CreateGameButton("🎯 Бросить кости", "Случайное число от 1 до 6");
            diceGame.Click += (s, args) => PlayDiceGame();
            gamesStack.Children.Add(diceGame);

            var coinGame = CreateGameButton("🪙 Подбросить монетку", "Орел или решка");
            coinGame.Click += (s, args) => PlayCoinGame();
            gamesStack.Children.Add(coinGame);

            rightPanelContent.Children.Add(gamesStack);
        }

        private Button CreateGameButton(string title, string description)
        {
            var button = new Button
            {
                Content = new StackPanel
                {
                    Children =
                    {
                        new TextBlock
                        {
                            Text = title,
                            Foreground = Brushes.White,
                            FontWeight = FontWeights.SemiBold,
                            FontSize = 12
                        },
                        new TextBlock
                        {
                            Text = description,
                            Foreground = Brushes.LightGray,
                            FontSize = 10
                        }
                    }
                },
                Background = new SolidColorBrush(Color.FromArgb(255, 44, 62, 80)),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(15, 10, 15, 10),
                Margin = new Thickness(0, 0, 0, 5),
                Cursor = Cursors.Hand
            };

            button.MouseEnter += (s, e) => button.Background = new SolidColorBrush(Color.FromArgb(255, 52, 73, 94));
            button.MouseLeave += (s, e) => button.Background = new SolidColorBrush(Color.FromArgb(255, 44, 62, 80));

            return button;
        }

        private void PlayDiceGame()
        {
            var random = new Random();
            var result = random.Next(1, 7);
            AddSystemMessage($"🎯 {txtUsername.Text} бросил кости: выпало {result}!");
        }

        private void PlayCoinGame()
        {
            var random = new Random();
            var result = random.Next(2) == 0 ? "Орел" : "Решка";
            AddSystemMessage($"🪙 {txtUsername.Text} подбросил монетку: {result}!");
        }

        private void SearchMessages(string searchText)
        {
            if (string.IsNullOrWhiteSpace(searchText) || searchText == "Введите текст для поиска...")
                return;

            var resultsPanel = new StackPanel();
            var foundCount = 0;

            foreach (var message in messages)
            {
                if (message.Text.IndexOf(searchText, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    var resultBorder = new Border
                    {
                        Background = new SolidColorBrush(Color.FromArgb(255, 44, 62, 80)),
                        CornerRadius = new CornerRadius(6),
                        Padding = new Thickness(10),
                        Margin = new Thickness(0, 0, 0, 5)
                    };

                    var resultStack = new StackPanel();
                    resultStack.Children.Add(new TextBlock
                    {
                        Text = $"{message.Sender} ({message.Time})",
                        Foreground = Brushes.LightBlue,
                        FontSize = 10
                    });
                    resultStack.Children.Add(new TextBlock
                    {
                        Text = message.Text,
                        Foreground = Brushes.White,
                        FontSize = 11,
                        TextWrapping = TextWrapping.Wrap
                    });

                    resultBorder.Child = resultStack;
                    resultsPanel.Children.Add(resultBorder);
                    foundCount++;
                }
            }

            if (foundCount == 0)
            {
                var noResults = new TextBlock
                {
                    Text = "Сообщения не найдены",
                    Foreground = Brushes.LightGray,
                    FontSize = 12,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 20, 0, 0)
                };
                resultsPanel.Children.Add(noResults);
            }

            rightPanelContent.Children.Clear();

            var scrollViewer = new ScrollViewer
            {
                Content = resultsPanel,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                MaxHeight = 400
            };

            rightPanelContent.Children.Add(scrollViewer);
        }
        #endregion

        #region Функции отправки файлов и закрепления
        private void AttachImage_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var openFileDialog = new OpenFileDialog
                {
                    Filter = "Изображения (*.jpg;*.jpeg;*.png;*.gif;*.bmp)|*.jpg;*.jpeg;*.png;*.gif;*.bmp|Все файлы (*.*)|*.*",
                    Title = "Выберите изображение"
                };

                if (openFileDialog.ShowDialog() == true)
                {
                    var filePath = openFileDialog.FileName;
                    var fileName = System.IO.Path.GetFileName(filePath);

                    // Загружаем изображение для предпросмотра
                    var imageSource = new BitmapImage();
                    imageSource.BeginInit();
                    imageSource.UriSource = new Uri(filePath);
                    imageSource.EndInit();

                    var imageMessage = new MessageModel
                    {
                        Text = $"🖼️ Изображение: {fileName}",
                        Sender = txtUsername.Text,
                        Time = DateTime.Now.ToString("HH:mm"),
                        Alignment = HorizontalAlignment.Right,
                        Background = new LinearGradientBrush(
                            Color.FromArgb(255, 79, 172, 254),
                            Color.FromArgb(255, 0, 242, 254),
                            45),
                        TextColor = Brushes.White,
                        TimeColor = Brushes.White,
                        StatusIcon = "✓",
                        HasImage = true,
                        ImageSource = imageSource,
                        FileName = fileName
                    };

                    messages.Add(imageMessage);

                    if (writer != null && isConnected)
                    {
                        writer.WriteLineAsync($"FILE:IMAGE|{fileName}|{txtUsername.Text}");
                    }

                    ScrollToBottom();
                    ShowInfoMessage($"Изображение {fileName} отправлено");
                }
            }
            catch (Exception ex)
            {
                ShowErrorMessage($"Ошибка прикрепления изображения: {ex.Message}");
            }
        }

        private void AttachFile_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var openFileDialog = new OpenFileDialog
                {
                    Filter = "Все файлы (*.*)|*.*",
                    Title = "Выберите файл"
                };

                if (openFileDialog.ShowDialog() == true)
                {
                    var filePath = openFileDialog.FileName;
                    var fileName = System.IO.Path.GetFileName(filePath);
                    var fileSize = new FileInfo(filePath).Length;
                    var fileSizeText = fileSize < 1024 ? $"{fileSize} Б" :
                                      fileSize < 1048576 ? $"{fileSize / 1024} КБ" :
                                      $"{fileSize / 1048576} МБ";

                    var fileMessage = new MessageModel
                    {
                        Text = $"📎 Файл: {fileName} ({fileSizeText})",
                        Sender = txtUsername.Text,
                        Time = DateTime.Now.ToString("HH:mm"),
                        Alignment = HorizontalAlignment.Right,
                        Background = new LinearGradientBrush(
                            Color.FromArgb(255, 79, 172, 254),
                            Color.FromArgb(255, 0, 242, 254),
                            45),
                        TextColor = Brushes.White,
                        TimeColor = Brushes.White,
                        StatusIcon = "✓",
                        HasFile = true,
                        FilePath = filePath,
                        FileName = fileName
                    };

                    messages.Add(fileMessage);

                    if (writer != null && isConnected)
                    {
                        writer.WriteLineAsync($"FILE:ATTACHMENT|{fileName}|{fileSize}|{txtUsername.Text}");
                    }

                    ScrollToBottom();
                    ShowInfoMessage($"Файл {fileName} отправлен");
                }
            }
            catch (Exception ex)
            {
                ShowErrorMessage($"Ошибка прикрепления файла: {ex.Message}");
            }
        }

        private void VoiceMessage_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (voiceRecordTimer.IsEnabled)
                {
                    // Останавливаем запись
                    voiceRecordTimer.Stop();
                    var duration = voiceRecordSeconds;
                    voiceRecordSeconds = 0;

                    var voiceMessage = new MessageModel
                    {
                        Text = $"🎤 Голосовое сообщение",
                        Sender = txtUsername.Text,
                        Time = DateTime.Now.ToString("HH:mm"),
                        Alignment = HorizontalAlignment.Right,
                        Background = new LinearGradientBrush(
                            Color.FromArgb(255, 79, 172, 254),
                            Color.FromArgb(255, 0, 242, 254),
                            45),
                        TextColor = Brushes.White,
                        TimeColor = Brushes.White,
                        StatusIcon = "✓",
                        HasVoice = true,
                        VoiceDuration = $"({duration} сек.)"
                    };

                    messages.Add(voiceMessage);

                    if (writer != null && isConnected)
                    {
                        writer.WriteLineAsync($"VOICE:{duration}|{txtUsername.Text}");
                    }

                    ScrollToBottom();
                    ShowInfoMessage($"Голосовое сообщение ({duration} сек.) отправлено");
                }
                else
                {
                    // Начинаем запись
                    var result = MessageBox.Show("Начать запись голосового сообщения?", "Голосовое сообщение",
                        MessageBoxButton.YesNo, MessageBoxImage.Question);

                    if (result == MessageBoxResult.Yes)
                    {
                        voiceRecordSeconds = 0;
                        voiceRecordTimer.Start();
                        ShowInfoMessage("🎤 Запись голосового сообщения... Нажмите еще раз для остановки");
                    }
                }
            }
            catch (Exception ex)
            {
                ShowErrorMessage($"Ошибка записи голосового сообщения: {ex.Message}");
            }
        }

        private void PlayVoiceMessage_Click(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            if (button?.Tag is MessageModel message)
            {
                ShowInfoMessage($"🎧 Воспроизведение голосового сообщения от {message.Sender}");
                // В реальном приложении здесь было бы воспроизведение аудио
            }
        }

        private void PinMessage_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var menuItem = sender as MenuItem;
                if (menuItem?.DataContext is MessageModel message)
                {
                    if (pinnedMessages.Count >= 5)
                    {
                        ShowErrorMessage("Можно закрепить не более 5 сообщений");
                        return;
                    }

                    if (!pinnedMessages.Contains(message))
                    {
                        pinnedMessages.Add(message);

                        // Отправляем информацию о закреплении на сервер
                        if (writer != null && isConnected)
                        {
                            writer.WriteLineAsync($"PIN:{message.Text}|{message.Sender}|{message.Time}");
                        }

                        ShowInfoMessage("Сообщение закреплено");

                        if (rightPanelTitle.Text == "📌 Закрепленные")
                        {
                            PinnedMessages_Click(null, null);
                        }
                    }
                    else
                    {
                        ShowInfoMessage("Сообщение уже закреплено");
                    }
                }
            }
            catch (Exception ex)
            {
                ShowErrorMessage($"Ошибка закрепления сообщения: {ex.Message}");
            }
        }
        #endregion

        #region Контекстное меню сообщений
        private void ReplyMessage_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var menuItem = sender as MenuItem;
                if (menuItem?.DataContext is MessageModel message)
                {
                    txtMessage.Text = $"Ответ на: {message.Sender} - {message.Text}\n";
                    txtMessage.Focus();
                    txtMessage.CaretIndex = txtMessage.Text.Length;
                }
            }
            catch (Exception ex)
            {
                ShowErrorMessage($"Ошибка ответа: {ex.Message}");
            }
        }

        private void CopyMessage_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var menuItem = sender as MenuItem;
                if (menuItem?.DataContext is MessageModel message)
                {
                    Clipboard.SetText(message.Text);
                    ShowInfoMessage("Текст скопирован в буфер обмена");
                }
            }
            catch (Exception ex)
            {
                ShowErrorMessage($"Ошибка копирования: {ex.Message}");
            }
        }

        private void DeleteMessage_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var menuItem = sender as MenuItem;
                if (menuItem?.DataContext is MessageModel message)
                {
                    messages.Remove(message);
                    ShowInfoMessage("Сообщение удалено");
                }
            }
            catch (Exception ex)
            {
                ShowErrorMessage($"Ошибка удаления: {ex.Message}");
            }
        }

        private void AddReaction_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var menuItem = sender as MenuItem;
                var reaction = menuItem?.Header.ToString();
                var parentMenuItem = menuItem?.Parent as MenuItem;

                if (parentMenuItem?.DataContext is MessageModel message)
                {
                    if (!message.Reactions.Contains(reaction))
                    {
                        message.Reactions.Add(reaction);
                        message.HasReactions = true;
                    }
                    ShowInfoMessage($"Добавлена реакция: {reaction}");
                }
            }
            catch (Exception ex)
            {
                ShowErrorMessage($"Ошибка добавления реакции: {ex.Message}");
            }
        }
        #endregion

        #region Дополнительные функции
        private void ToggleEmojiPanel_Click(object sender, RoutedEventArgs e)
        {
            emojiPanel.Visibility = emojiPanel.Visibility == Visibility.Visible
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        private void EmojiButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var button = sender as Button;
                if (button != null)
                {
                    txtMessage.Text += button.Content.ToString();
                    txtMessage.Focus();
                    txtMessage.CaretIndex = txtMessage.Text.Length;
                }
            }
            catch (Exception ex)
            {
                ShowErrorMessage($"Ошибка добавления эмодзи: {ex.Message}");
            }
        }

        private void ToggleTheme_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (mainBorder.Background == this.Resources["MainGradient"] as LinearGradientBrush)
                {
                    mainBorder.Background = this.Resources["DarkGradient"] as LinearGradientBrush;
                    ShowInfoMessage("Тема изменена на темную");
                }
                else
                {
                    mainBorder.Background = this.Resources["MainGradient"] as LinearGradientBrush;
                    ShowInfoMessage("Тема изменена на основную");
                }
            }
            catch (Exception ex)
            {
                ShowErrorMessage($"Ошибка смены темы: {ex.Message}");
            }
        }

        private void ToggleNotifications_Click(object sender, RoutedEventArgs e)
        {
            ShowInfoMessage("Настройки уведомлений открыты");
        }

        private void ClearChat_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                messages.Clear();
                ShowInfoMessage("Чат очищен");
            }
            catch (Exception ex)
            {
                ShowErrorMessage($"Ошибка очистки чата: {ex.Message}");
            }
        }

        private void ReplyButton_Click(object sender, RoutedEventArgs e)
        {
            ShowInfoMessage("Ответ на сообщение");
        }

        private void ReactButton_Click(object sender, RoutedEventArgs e)
        {
            ShowInfoMessage("Реакция на сообщение");
        }
        #endregion

        #region Обработчики событий окна
        private void MinimizeButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                this.WindowState = WindowState.Minimized;
            }
            catch (Exception ex)
            {
                ShowErrorMessage($"Ошибка минимизации: {ex.Message}");
            }
        }

        private void MaximizeButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                this.WindowState = this.WindowState == WindowState.Maximized
                    ? WindowState.Normal
                    : WindowState.Maximized;
            }
            catch (Exception ex)
            {
                ShowErrorMessage($"Ошибка изменения размера: {ex.Message}");
            }
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                cancellationTokenSource?.Cancel();
                server?.Stop();
                client?.Close();
                voiceRecordTimer.Stop();
                this.Close();
            }
            catch (Exception ex)
            {
                ShowErrorMessage($"Ошибка закрытия: {ex.Message}");
            }
        }
        #endregion

        #region Вспомогательные методы
        private void ScrollToBottom()
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                messagesScroll.ScrollToEnd();
            }), DispatcherPriority.Background);
        }

        private void UpdateStatus(string status, Color color)
        {
            Dispatcher.Invoke(new Action(() =>
            {
                StatusPanel.Children.Clear();
                var ellipse = new Ellipse
                {
                    Width = 6,
                    Height = 6,
                    Fill = new SolidColorBrush(color),
                    Margin = new Thickness(0, 0, 5, 0)
                };
                var textBlock = new TextBlock
                {
                    Text = status,
                    Foreground = Brushes.White,
                    FontSize = 11
                };
                StatusPanel.Children.Add(ellipse);
                StatusPanel.Children.Add(textBlock);
            }));
        }

        private void AddSystemMessage(string message)
        {
            messages.Add(new MessageModel
            {
                Text = message,
                Sender = "Система",
                Time = DateTime.Now.ToString("HH:mm"),
                Alignment = HorizontalAlignment.Center,
                Background = new SolidColorBrush(Color.FromArgb(255, 44, 62, 80)),
                TextColor = Brushes.White,
                TimeColor = Brushes.Gray
            });
            ScrollToBottom();
        }

        private void ShowErrorMessage(string message)
        {
            MessageBox.Show(message, "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        private void ShowInfoMessage(string message)
        {
            AddSystemMessage($"💡 {message}");
        }
        #endregion
    }

    #region Модели данных
    public class MessageModel
    {
        public string Text { get; set; }
        public string Sender { get; set; }
        public string Time { get; set; }
        public HorizontalAlignment Alignment { get; set; }
        public Brush Background { get; set; }
        public Brush TextColor { get; set; }
        public Brush TimeColor { get; set; } = Brushes.Gray;
        public string StatusIcon { get; set; } = "✓";
        public bool HasReply { get; set; }
        public string ReplySender { get; set; }
        public string ReplyText { get; set; }
        public bool HasReactions { get; set; }
        public ObservableCollection<string> Reactions { get; set; } = new ObservableCollection<string>();
        public bool HasImage { get; set; }
        public bool HasFile { get; set; }
        public bool HasVoice { get; set; }
        public ImageSource ImageSource { get; set; }
        public string FilePath { get; set; }
        public string FileName { get; set; }
        public string VoiceDuration { get; set; }
    }

    public class UserModel
    {
        public string Username { get; set; }
        public Brush StatusColor { get; set; } = Brushes.Green;
        public string StatusIcon { get; set; } = "🟢";
    }
    #endregion
}