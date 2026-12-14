using System;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using SyslogHmi.Ai;
using SyslogHmi.Services;

namespace SyslogHmi.ViewModels
{
    /// <summary>Who an entry of the chat belongs to.</summary>
    public enum ChatRole { User, Assistant, Tool, Error }

    /// <summary>One entry of the chat.</summary>
    public sealed class ChatEntry : ViewModelBase
    {
        public ChatRole Role { get; init; }
        public string Text { get; set => SetProperty(ref field, value); } = string.Empty;

        /// <summary>The query a tool ran, to open it in SQL Analysis; null if there was none.</summary>
        public string Sql { get; init; }

        /// <summary>What the tool gave the model.</summary>
        public string Detail { get; init; }
    }

    /// <summary>Questions to the model about the stored traces.</summary>
    public sealed class ChatViewModel : ViewModelBase, IAgentObserver
    {
        private readonly SettingsService _settings;
        private readonly Func<(IChatModel Model, IDisposable Owner)> _connect;
        private readonly TraceTools _tools;
        private readonly SynchronizationContext _ui = SynchronizationContext.Current;
        private TraceAgent _agent;
        private IDisposable _connection;
        private CancellationTokenSource _running;
        private ChatEntry _answer;

        public ChatViewModel(SettingsService settings, ITraceStore database, Func<(IChatModel, IDisposable)> connect = null)
        {
            _settings = settings;
            _tools = new TraceTools(database);
            _connect = connect ?? (() =>
            {
                var client = new ChatClient(settings.Current.Ai, SettingsService.Unprotect(settings.Current.Ai.ProtectedApiKey));
                return (client, client);
            });

            SendCommand = new RelayCommand(async void (_) => await SendAsync(), _ => !IsBusy && !string.IsNullOrWhiteSpace(Question));
            StopCommand = new RelayCommand(_ => Cancel(), _ => IsBusy);
            NewChatCommand = new RelayCommand(_ => NewChat(), _ => !IsBusy);
            OpenQueryCommand = new RelayCommand(sql => OpenQueryRequested?.Invoke(this, (string)sql));
            UseSuggestionCommand = new RelayCommand(text => Question = (string)text);

            // Another server or model: the next question starts with them
            settings.Changed += (_, _) =>
            {
                if (!IsBusy) Disconnect();
                OnPropertyChanged(nameof(ServerInfo));
            };
        }

        /// <summary>The user wants to see a query of the model in the SQL Analysis tab.</summary>
        public event EventHandler<string> OpenQueryRequested;

        public ObservableCollection<ChatEntry> Entries { get; } = [];

        public string Question { get; set => SetProperty(ref field, value); } = string.Empty;
        public bool IsBusy { get; private set => SetProperty(ref field, value); }
        public string Status { get; private set => SetProperty(ref field, value); } = string.Empty;

        /// <summary>Where the traces the model reads are sent.</summary>
        public string ServerInfo
        {
            get
            {
                var ai = _settings.Current.Ai;
                var model = string.IsNullOrEmpty(ai.Model) ? "first model loaded" : ai.Model;
                return $"{model} · {ai.BaseUrl}" + (ChatClient.IsRemote(ai.BaseUrl) ? " · the traces it reads are sent to that server" : "");
            }
        }

        public string[] Suggestions { get; } =
        [
            "Summarise the errors of the last 24 hours",
            "Which hosts have the most problems, and why?",
            "Are there signs of failed logins or attacks?",
            "What changed in the last hour compared with the one before?"
        ];

        public ICommand SendCommand { get; }
        public ICommand StopCommand { get; }
        public ICommand NewChatCommand { get; }
        public ICommand OpenQueryCommand { get; }
        public ICommand UseSuggestionCommand { get; }

        public async Task SendAsync()
        {
            var question = Question?.Trim();
            if (IsBusy || string.IsNullOrEmpty(question)) return;

            IsBusy = true;
            Status = "Thinking...";
            Question = string.Empty;
            _answer = null;
            Entries.Add(new ChatEntry { Role = ChatRole.User, Text = question });
            using var running = _running = new CancellationTokenSource();
            try
            {
                if (_agent == null)
                {
                    var (model, owner) = _connect();
                    _connection = owner;
                    _agent = new TraceAgent(model, _tools, _settings.Current.Ai.MaxToolRounds);
                }

                var agent = _agent;
                await Task.Run(() => agent.AskAsync(question, this, running.Token));
                Status = string.Empty;
            }
            catch (OperationCanceledException)
            {
                Status = "Stopped";
            }
            catch (Exception ex)
            {
                Entries.Add(new ChatEntry { Role = ChatRole.Error, Text = ex.Message });
                Status = string.Empty;
                if (string.IsNullOrEmpty(Question)) Question = question; // To try again without writing it
            }
            finally
            {
                _running = null;
                IsBusy = false;
                CommandManager.InvalidateRequerySuggested();
            }
        }

        public void Cancel() => _running?.Cancel();

        /// <summary>The answers are about the traces of another store.</summary>
        public void Reset()
        {
            Cancel();
            NewChat();
        }

        private void NewChat()
        {
            Disconnect();
            Entries.Clear();
            Status = string.Empty;
        }

        private void Disconnect()
        {
            _agent = null;
            _connection?.Dispose();
            _connection = null;
        }

        void IAgentObserver.OnText(string text) => OnUi(() =>
        {
            if (_answer == null)
            {
                text = text.TrimStart();
                if (text.Length == 0) return;
                Entries.Add(_answer = new ChatEntry { Role = ChatRole.Assistant });
            }

            _answer.Text += text;
        });

        void IAgentObserver.OnTool(string name, string arguments, string sql, string result) => OnUi(() =>
        {
            _answer = null; // What it writes after the tool goes below
            Entries.Add(new ChatEntry { Role = ChatRole.Tool, Text = name, Sql = sql, Detail = result });
            Status = "Reading the traces...";
        });

        private void OnUi(Action action)
        {
            if (_ui == null) action();
            else _ui.Post(_ => action(), null);
        }
    }
}
