using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using MyTaskApp.Application.Abstractions;
using MyTaskApp.Application.Agents;
using MyTaskApp.Application.Deadlines;
using MyTaskApp.Application.Development;
using MyTaskApp.Application.Devices;
using MyTaskApp.Application.External;
using MyTaskApp.Application.External.Jira;
using MyTaskApp.Application.Lifecycle;
using MyTaskApp.Application.Planning;
using MyTaskApp.Application.Reminders;
using MyTaskApp.Application.Remote;
using MyTaskApp.Application.StickyNotes;
using MyTaskApp.Application.Tags;
using MyTaskApp.Application.Tasks;
using MyTaskApp.Application.Terminals;
using MyTaskApp.Application.TimeTracking;
using MyTaskApp.Desktop.Composition;
using MyTaskApp.Desktop.Terminals;
using MyTaskApp.Domain;
using MyTaskApp.Domain.Deadlines;
using MyTaskApp.Domain.Devices;
using MyTaskApp.Domain.External;
using MyTaskApp.Domain.Lifecycle;
using MyTaskApp.Domain.Planning;
using MyTaskApp.Domain.TimeTracking;

namespace MyTaskApp.Desktop.ViewModels;

/// <summary>
/// O que a view acabou de fazer na coleção: a linha saiu de <paramref name="From"/>
/// e chegou em <paramref name="To"/>. Guarda a origem para o caminho de falha
/// poder desfazer exatamente o movimento que foi feito.
/// </summary>
public sealed record SectionReorder(TodaySectionViewModel Section, int From, int To);

/// <summary>Um atalho de prazo pedido no menu de uma linha (ADR-050).</summary>
public sealed record DeadlineShortcutRequest(TaskRowViewModel Row, DeadlineShortcut Shortcut);

/// <summary>Um atalho de "Lançar horas" no menu de uma linha: a duração que acabou agora (ADR-052).</summary>
public sealed record RecentTimeRequest(TaskRowViewModel Row, TimeSpan Duration);

/// <summary>Um lugar no menu "Onde aparece" da linha (ADR-062).</summary>
public sealed record PlacementChoice(TaskRowViewModel Row, string Label, DevicePlacement Placement, bool IsCurrent);

/// <summary>
/// Tela "Hoje" (§9). Não decide o que é atrasado nem o que é "agora" — isso é do
/// domínio. Aqui só apresenta o resultado e traduz falha em mensagem.
/// </summary>
public sealed partial class TodayViewModel(
    IUseCaseRunner runner,
    IConfirmationDialog confirmation,
    IClipboardWriter clipboard,
    TimeProvider timeProvider,
    ILogger<TodayViewModel> logger,
    IShellLauncher? shell = null,
    // O relógio do cronômetro é do app, não do quadro: a janela da tarefa lê o
    // mesmo. Opcional para os testes que não falam de tempo (ADR-052).
    ActiveTimerViewModel? activeTimer = null,
    // Quem é "este computador" (ADR-062). Sem ele, a lista é a de sempre.
    DevicePlacementState? placements = null,
    // "Lançar horas" no menu da linha (ADR-052): a hora de parede do usuário e
    // o diálogo do período. Sem eles, o menu não lança nada.
    IUserClock? userClock = null,
    ITimeEntryEditor? timeEntryEditor = null,
    // O selo da conversa sem terminal (ADR-092) abre a conversa, não um terminal.
    ManagedConversationOpener? conversations = null,
    // O selo do Claude de outra máquina (ADR-103) segue o terminal de lá.
    RemoteTerminalWindows? remoteTerminals = null,
    AutomaticExternalRefresh? automaticRefresh = null) : ObservableObject, IDisposable
{
    /// <summary>
    /// O rótulo "aguardando há N minutos" envelhece sozinho, então o quadro
    /// precisa se refrescar. De quebra resolve um problema que já existia: sem
    /// isto, AGORA e ATRASADAS ficavam congeladas enquanto a janela estivesse
    /// aberta.
    /// </summary>
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromSeconds(60);

    private const string NothingForToday = "Nada para hoje. Aproveite.";

    private const string EverythingDone = "Tudo concluído. Aproveite.";

    /// <summary>A confirmação do clique que copia o título de uma linha.</summary>
    private const string CopiedMessage = "Texto copiado.";

    private ITimer? _refresh;

    private long _loadVersion;

    /// <summary>
    /// Uma gravação de etiquetas por vez. Cada clique manda o conjunto inteiro,
    /// e dois cliques rápidos em voo ao mesmo tempo poderiam chegar ao banco na
    /// ordem trocada — o primeiro conjunto sobrescreveria o segundo.
    /// </summary>
    private readonly SemaphoreSlim _tagSaves = new(1, 1);

    /// <summary>
    /// O último quadro carregado. Esconder as concluídas remonta a lista sem
    /// que nada tenha mudado no banco — sem isto, trocar de modo custaria uma
    /// consulta.
    /// </summary>
    private TodayBoard? _board;

    /// <summary>
    /// O que o Git disse de cada worktree na última conferência (ADR-034). As
    /// linhas nascem com isto aplicado: sem o cache, o refresh de 60 s apagaria
    /// as cores e a lista piscaria até o Git responder de novo.
    /// </summary>
    private readonly Dictionary<Guid, WorktreeSync> _worktreeSync = [];

    /// <summary>A PR aberta de cada worktree, pelo mesmo motivo (ADR-047).</summary>
    private readonly Dictionary<Guid, PullRequestInfo> _worktreePullRequests = [];

    /// <summary>
    /// As pendências de agente em que o usuário já clicou (ADR-037). Só em
    /// memória: a borda pulsa de novo ao reabrir o app, e isso é aceitável —
    /// o agente continua esperando.
    /// </summary>
    private readonly HashSet<AgentAlertKey> _seenAgentAlerts = [];

    /// <summary>
    /// O Claude das outras máquinas, pela última leitura do quadro remoto
    /// (ADR-103). As linhas nascem com ele: o refresh de 60 s não apaga o selo.
    /// </summary>
    private ILookup<Guid, RemoteClaudeState> _remoteClaude = Array.Empty<RemoteClaudeState>().ToLookup(state => state.TaskId);

    /// <summary>Descarta a resposta de uma conferência que outra mais nova já superou.</summary>
    private int _worktreeProbe;

    /// <summary>Só descarta o relógio que ele mesmo criou; o do contêiner é do app.</summary>
    private readonly bool _ownsActiveTimer = activeTimer is null;

    /// <summary>O cronômetro que corre, com o relógio que a linha e a faixa desenham (ADR-052).</summary>
    public ActiveTimerViewModel ActiveTimer { get; } = activeTimer ?? new ActiveTimerViewModel(timeProvider);

    /// <summary>De qual computador a lista mostra, e para onde vai a captura (ADR-062).</summary>
    public DeviceViewSelectorViewModel Devices { get; } = new(placements);

    /// <summary>A troca de visão recarrega a lista; ligada uma vez, na primeira carga.</summary>
    private bool _devicesWired;

    /// <summary>O último envio, para o "Desfazer" da mensagem (ADR-062).</summary>
    private (Guid TaskId, DevicePlacement Placement)? _undoPlacement;

    /// <summary>A mensagem é de um envio: o "Desfazer" aparece junto.</summary>
    [ObservableProperty]
    private bool _canUndoPlacement;

    /// <summary>
    /// A linha do cronômetro, se ela estiver na tela. Sem ela — tarefa de amanhã,
    /// seção escondida —, a faixa acima da lista é o único lugar do ⏹.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActiveTimerOffBoard))]
    private TaskRowViewModel? _activeTimerRow;

    /// <summary>
    /// A faixa aparece na janela normal só quando a linha não está à vista; no
    /// HUD ela aparece sempre (é a regra de estilo <c>TodayView.hud</c>).
    /// </summary>
    public bool IsActiveTimerOffBoard => ActiveTimer.IsRunning && ActiveTimerRow is null;

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string? _errorMessage;

    /// <summary>
    /// A confirmacao de que deu certo (§12). Some sozinha: qualquer operacao
    /// seguinte a limpa, e o refresh de 60 s garante que ela nao fique na tela
    /// depois que o usuario ja seguiu adiante.
    /// </summary>
    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    private bool _isEmpty;

    /// <summary>
    /// Dia vazio e dia terminado não são a mesma coisa — e com as concluídas
    /// fora da lista o segundo passa a aparecer bem mais.
    /// </summary>
    [ObservableProperty]
    private string _emptyMessage = NothingForToday;

    /// <summary>
    /// Tira a seção das concluídas da lista. Quem liga é a moldura — fixado, o
    /// painel é um canto de tela e cada linha custa altura, então o que já foi
    /// feito não pode empurrar o que falta para fora da vista. Os números do
    /// cabeçalho continuam contando tudo: esconder não é desfazer.
    /// </summary>
    [ObservableProperty]
    private bool _hideCompleted;

    /// <summary>
    /// No HUD, PRAZOS mostra só o que aperta — atrasada, hoje, amanhã (§10). O
    /// prazo de daqui a duas semanas continua na janela normal, e os números
    /// continuam contando tudo, como em <see cref="HideCompleted"/>.
    /// </summary>
    [ObservableProperty]
    private bool _pressingDeadlinesOnly;

    /// <summary>Texto da captura rápida: uma tarefa por linha.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CaptureCommand))]
    [NotifyPropertyChangedFor(nameof(CaptureLinkLabel))]
    private string _captureText = string.Empty;

    /// <summary>
    /// As issues escolhidas no autocomplete, pela chave (ADR-045). Só valem as
    /// que ainda abrem uma linha na hora de capturar: apagar a chave da caixa é
    /// desfazer o vínculo.
    /// </summary>
    private readonly Dictionary<IssueKey, ExternalTask> _captureLinks = [];

    /// <summary>
    /// Progresso do dia. Vive aqui, e não na view, porque o cabeçalho, a
    /// pílula do modo recolhido e o balão da bandeja mostram o mesmo número —
    /// e dois deles nem são XAML.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProgress))]
    private int _totalCount;

    [ObservableProperty]
    private int _completedCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPending))]
    private int _pendingCount;

    /// <summary>"3 de 7 concluídas".</summary>
    [ObservableProperty]
    private string _progressLabel = string.Empty;

    /// <summary>"3 tarefas pendentes" — o resumo do modo recolhido.</summary>
    [ObservableProperty]
    private string _pendingLabel = string.Empty;

    /// <summary>
    /// "3 pendentes" — o que cabe na pílula ao lado dos seis botões. A frase
    /// inteira fica no tooltip.
    /// </summary>
    [ObservableProperty]
    private string _pendingShortLabel = string.Empty;

    /// <summary>"3/7" — a versão que cabe no cabeçalho compacto.</summary>
    [ObservableProperty]
    private string _countLabel = string.Empty;

    /// <summary>0 a 100, para a barra fina do cabeçalho.</summary>
    [ObservableProperty]
    private double _progressValue;

    /// <summary>Dia vazio não mostra barra de progresso de nada sobre nada.</summary>
    public bool HasProgress => TotalCount > 0;

    /// <summary>O número na pílula do HUD recolhido some quando não falta nada.</summary>
    public bool HasPending => PendingCount > 0;

    /// <summary>
    /// Quantas tarefas ainda esperam. A bandeja escuta para virar o balão num
    /// contador — é o "badge" discreto, sem janela nenhuma.
    /// </summary>
    public event Action<int>? PendingChanged;

    public ObservableCollection<TodaySectionViewModel> Sections { get; } = [];

    /// <summary>Sem texto não há o que capturar — o botão fica desabilitado.</summary>
    public bool CanCapture => !string.IsNullOrWhiteSpace(CaptureText);

    /// <summary>
    /// Há um arrasto em curso, e ele é dono da lista.
    /// </summary>
    /// <remarks>
    /// O refresh de 60 s recria as seções do zero. Se isso acontecer no meio de
    /// um arrasto, os containers somem debaixo do ponteiro e o item levantado
    /// fica na tela apontando para uma linha que não existe mais. Um arrasto
    /// atravessa a fronteira do tique com facilidade, então a guarda é aqui e
    /// não na view.
    /// </remarks>
    public bool IsReordering { get; set; }

    /// <summary>
    /// O seletor de etiquetas de alguma linha está aberto. O refresh de 60 s
    /// espera: recriar as linhas fecharia o seletor no meio da escolha.
    /// </summary>
    public bool IsPickingTags { get; private set; }

    /// <summary>
    /// As etiquetas escolhidas no botão da caixa de captura. Valem para todas as
    /// linhas da captura e continuam marcadas para a seguinte, até o usuário
    /// desmarcar (ADR-025).
    /// </summary>
    public TaskTagsViewModel CaptureTags { get; } = TaskTagsViewModel.Draft();

    /// <summary>O autocomplete do Jira embaixo da caixa de captura (ADR-045).</summary>
    public IssueSuggestionsViewModel CaptureSuggestions { get; } = new(runner, timeProvider, logger);

    /// <summary>O painel "Histórico · 7 dias" do ↺ do cabeçalho (ADR-053).</summary>
    public ActivityHistoryViewModel History { get; } = new(runner, logger);

    /// <summary>
    /// "GAECO-1234 · BUG — será vinculada ao Jira": a confirmação, embaixo da
    /// caixa, de que a linha vai nascer ligada à issue. <c>null</c> = nenhuma.
    /// </summary>
    public string? CaptureLinkLabel
    {
        get
        {
            var linked = LinkedCaptureIssues();

            return linked.Count switch
            {
                0 => null,
                1 => $"{linked[0].Id} · {IssueTypes.Label(linked[0].IssueType)} — será vinculada ao Jira",
                _ => $"{string.Join(", ", linked.Select(issue => issue.Id))} — serão vinculadas ao Jira",
            };
        }
    }

    /// <summary>
    /// O usuário escolheu uma issue para a linha <paramref name="lineIndex"/>.
    /// A linha vira <c>CHAVE título</c>: o título da issue, ou o que já vinha
    /// depois de uma chave digitada à mão. Devolve onde o cursor deve ficar —
    /// no fim da linha, para continuar escrevendo.
    /// </summary>
    public int LinkCaptureLine(int lineIndex, ExternalTask issue)
    {
        var lines = CaptureText.Split('\n');
        var index = Math.Clamp(lineIndex, 0, lines.Length - 1);
        var line = lines[index];
        var carriage = line.EndsWith('\r') ? "\r" : string.Empty;

        var title = IssueKey.TryParsePrefix(line, out _, out var rest) && rest.Length > 0
            ? rest
            : ExternalLink.TaskTitleFor(issue.Title);

        lines[index] = $"{issue.Id} {title}{carriage}";

        if (IssueKey.TryParse(issue.Id, out var key))
        {
            _captureLinks[key] = issue;
        }

        CaptureText = string.Join('\n', lines);

        return lines.Take(index + 1).Sum(text => text.Length + 1) - 1 - carriage.Length;
    }

    /// <summary>
    /// Pergunta se há Jira conectado: sem ele, a caixa não sugere nada. Chamado
    /// ao abrir o app e quando a janela de Integrações conecta ou desconecta.
    /// </summary>
    public async Task RefreshIssueSearchAsync(CancellationToken cancellationToken)
    {
        try
        {
            var connection = await runner.RunAsync<GetJiraConnectionHandler, JiraConnection>(
                (handler, token) => handler.HandleAsync(new GetJiraConnection(), token),
                cancellationToken);

            CaptureSuggestions.IsAvailable = connection.IsConnected;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Sem saber, não sugere: a captura funciona igual sem Jira.
            logger.LogWarning(exception, "IssueSearchAvailabilityFailed");
            CaptureSuggestions.IsAvailable = false;
        }
    }

    /// <summary>O que a captura vai vincular agora. Para o teste conferir sem gravar.</summary>
    internal IReadOnlyList<ExternalTask> CaptureLinks => LinkedCaptureIssues();

    /// <summary>As issues escolhidas cuja chave ainda abre uma linha da caixa.</summary>
    private List<ExternalTask> LinkedCaptureIssues()
    {
        if (_captureLinks.Count == 0)
        {
            return [];
        }

        return CaptureText
            .Split('\n')
            .Select(line => IssueKey.TryParsePrefix(line, out var key, out _) ? key : (IssueKey?)null)
            .OfType<IssueKey>()
            .Distinct()
            .Select(key => _captureLinks.GetValueOrDefault(key))
            .OfType<ExternalTask>()
            .ToList();
    }

    private bool _refreshingExternal;

    public async Task RefreshVisibleIssuesAsync()
    {
        if (automaticRefresh is null || _refreshingExternal || IsReordering)
        {
            return;
        }

        _refreshingExternal = true;
        try
        {
            var token = CancellationToken.None;
            await LoadAsync(token);
            var now = timeProvider.GetUtcNow();
            var issues = Sections.SelectMany(section => section.Items)
                .Where(row => !row.IsCompleted && row.External is { } link
                    && link.Provider.Equals("Jira", StringComparison.OrdinalIgnoreCase)
                    && now - link.SyncedAt >= AutomaticExternalRefresh.Interval)
                .DistinctBy(row => row.TaskId)
                .OrderBy(row => row.External!.SyncedAt)
                .GroupBy(row => row.External!.Id, StringComparer.OrdinalIgnoreCase)
                .Take(10)
                .ToArray();

            var changed = false;
            foreach (var issue in issues)
            {
                foreach (var row in issue)
                {
                    try
                    {
                        var expected = row.External!;
                        if (await automaticRefresh.ReadAsync(expected, token) is { } fresh)
                        {
                            changed |= await runner.RunAsync<ApplyAutomaticExternalRefreshHandler, bool>(
                                (handler, ct) => handler.HandleAsync(row.TaskId, expected, fresh, ct), token);
                        }
                    }
                    catch (Exception exception)
                    {
                        logger.LogWarning(exception, "AutomaticExternalRefreshFailed {TaskId}", row.TaskId);
                    }
                }
            }

            if (changed)
            {
                await LoadAsync(token);
            }
        }
        finally
        {
            _refreshingExternal = false;
        }
    }

    [RelayCommand]
    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        if (IsReordering)
        {
            return;
        }

        if (!_devicesWired)
        {
            _devicesWired = true;
            Devices.ViewChanged += (_, _) => _ = LoadAsync(CancellationToken.None);
            History.FollowDevices(Devices);
        }

        var loadVersion = ++_loadVersion;
        TodayBoard? board = null;
        var view = Devices.View;

        var loaded = await TryAsync(
            async () => board = await runner.RunAsync<GetTodayBoardHandler, TodayBoard>(
                (handler, token) => handler.HandleAsync(view, token),
                cancellationToken),
            "Não foi possível carregar suas tarefas.");

        // Hooks, saídas de processos e o timer podem recarregar juntos.
        // Uma leitura antiga não pode restaurar um selo já encerrado.
        if (loaded && loadVersion == _loadVersion)
        {
            // Um ciclo de sincronização pode ter trazido um computador novo.
            Devices.Refresh();
            Show(board!);
            AnnounceArrivals(board!);
            BoardLoaded?.Invoke();

            // Sem await: o Git é lento perto do banco, e a lista não espera por
            // ele — as cores chegam quando ele responder.
            _ = RefreshWorktreesAsync();
        }
    }

    /// <summary>
    /// Registra o que foi escrito: cada linha vira uma tarefa de hoje. Recarrega
    /// o quadro em seguida para o usuário ver a lista aparecer.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanCapture))]
    public async Task CaptureAsync(CancellationToken cancellationToken)
    {
        var text = CaptureText;
        var tagIds = CaptureTags.SelectedIds;
        var links = LinkedCaptureIssues();
        var target = Devices.CaptureTarget;

        var captured = await TryAsync(
            () => runner.RunAsync<QuickCaptureHandler>(
                (handler, token) => handler.HandleAsync(new QuickCapture(text, tagIds, links, target?.Placement), token),
                cancellationToken),
            "Não foi possível salvar o que você escreveu.");

        if (!captured)
        {
            // Texto preservado: limpar a caixa depois de falhar apagaria o que o
            // usuário acabou de escrever, e não haveria como tentar de novo.
            return;
        }

        // As etiquetas ficam: quem registra uma leva de "Financeiro" costuma
        // registrar a próxima com a mesma etiqueta. Os vínculos, não: eram
        // destas linhas.
        _captureLinks.Clear();
        CaptureSuggestions.Reset();
        CaptureText = string.Empty;

        // O destino volta para este computador: mandar para o outro é exceção,
        // e a próxima anotação do dia quase sempre é daqui (ADR-062).
        Devices.ResetCaptureTarget();
        await LoadAsync(cancellationToken);

        if (target?.Placement is { IsEverywhere: false })
        {
            StatusMessage = $"Enviada para {DeviceName(target.Placement)}.";
        }
    }

    /// <summary>
    /// Guarda o ajuste de lembrete desta tarefa. A política fica na série, então
    /// vale para as ocorrências futuras também.
    /// </summary>
    [RelayCommand]
    public async Task SaveRowReminderAsync(
        TaskRowViewModel row,
        CancellationToken cancellationToken)
    {
        MyTaskApp.Domain.Reminders.ReminderPolicy policy;

        try
        {
            policy = row.Editor.ToPolicy();
        }
        catch (DomainException exception)
        {
            ErrorMessage = exception.Message;
            return;
        }

        var saved = await TryAsync(
            () => runner.RunAsync<SetTaskReminderHandler>(
                (handler, token) => handler.HandleAsync(
                    new SetTaskReminder(row.TaskId, policy), token),
                cancellationToken),
            "Não foi possível salvar o lembrete desta tarefa.");

        if (saved)
        {
            await LoadAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Um atalho de prazo do menu da linha (§9): "Amanhã", "Final da semana",
    /// "Em 3 dias". Sem abrir a tarefa — prazo de tarefa longa se ajusta de
    /// passagem.
    /// </summary>
    [RelayCommand]
    public async Task SetDeadlineShortcutAsync(
        DeadlineShortcutRequest request,
        CancellationToken cancellationToken)
    {
        TaskDeadlineView? view = null;

        var saved = await TryAsync(
            async () => view = await runner.RunAsync<SetDeadlineHandler, TaskDeadlineView>(
                (handler, token) => handler.HandleAsync(
                    new SetDeadlineShortcut(request.Row.OccurrenceId, request.Shortcut), token),
                cancellationToken),
            "Não foi possível definir o prazo desta tarefa.");

        if (saved)
        {
            await LoadAsync(cancellationToken);
            StatusMessage = $"Prazo: {view!.DateLabel}.";
        }
    }

    /// <summary>"Remover prazo": a tarefa volta a ser uma tarefa comum (§9).</summary>
    [RelayCommand]
    public async Task ClearDeadlineAsync(TaskRowViewModel row, CancellationToken cancellationToken)
    {
        var cleared = await TryAsync(
            () => runner.RunAsync<ClearDeadlineHandler>(
                (handler, token) => handler.HandleAsync(new ClearDeadline(row.OccurrenceId), token),
                cancellationToken),
            "Não foi possível remover o prazo desta tarefa.");

        if (cleared)
        {
            await LoadAsync(cancellationToken);
            StatusMessage = "Prazo removido.";
        }
    }

    /// <summary>
    /// "Personalizado…": dia e hora escolhidos à mão, no card de prazo da
    /// tarefa. A janela é do composition root, como a das anotações.
    /// </summary>
    public event Action<TaskRowViewModel>? DeadlineEditorRequested;

    [RelayCommand]
    public void EditDeadline(TaskRowViewModel row) => DeadlineEditorRequested?.Invoke(row);

    /// <summary>
    /// Pede a tela de configuração. O ViewModel não sabe abrir janela — quem
    /// sabe é o composition root, que escuta este evento.
    /// </summary>
    public event Action? SettingsRequested;

    [RelayCommand]
    public void OpenSettings() => SettingsRequested?.Invoke();

    /// <summary>Pede a janela de Arquivados/Lixeira/Retencao (§3, §5, §11).</summary>
    public event Action? DataManagementRequested;

    [RelayCommand]
    public void OpenDataManagement() => DataManagementRequested?.Invoke();

    /// <summary>
    /// Pede a tela de anotações desta linha (§12). Leva a linha inteira, e não
    /// só o identificador: o texto já veio no quadro, então a janela abre com o
    /// conteúdo na mão em vez de piscar vazia enquanto consulta o banco.
    /// </summary>
    public event Action<TaskRowViewModel>? NotesRequested;

    [RelayCommand]
    public void OpenNotes(TaskRowViewModel row) => NotesRequested?.Invoke(row);

    /// <summary>Pede um post-it novo, aberto e com o cursor no texto (ADR-054).</summary>
    public event Action? NewStickyNoteRequested;

    [RelayCommand]
    public void NewStickyNote() => NewStickyNoteRequested?.Invoke();

    /// <summary>Pede a lista de post-its, numa aba (ADR-054).</summary>
    public event Action<StickyNoteScope>? StickyNotesRequested;

    [RelayCommand]
    public void OpenStickyNotes(StickyNoteScope scope) => StickyNotesRequested?.Invoke(scope);

    /// <summary>Pede a janela de gerenciamento de etiquetas (ADR-025).</summary>
    public event Action? TagsRequested;

    [RelayCommand]
    public void OpenTags() => TagsRequested?.Invoke();

    /// <summary>Pede a janela de comandos globais (ADR-028).</summary>
    public event Action? CommandsRequested;

    [RelayCommand]
    public void OpenCommands() => CommandsRequested?.Invoke();

    /// <summary>Pede a janela de integrações — o Jira (ADR-045).</summary>
    public event Action? IntegrationsRequested;

    [RelayCommand]
    public void OpenIntegrations() => IntegrationsRequested?.Invoke();

    /// <summary>Pede a janela de bancos de dados — conexões, cópia e anonimização (ADR-056).</summary>
    public event Action? DatabaseOperationsRequested;

    [RelayCommand]
    public void OpenDatabaseOperations() => DatabaseOperationsRequested?.Invoke();

    /// <summary>Pede a janela do servidor MCP local (ADR-059).</summary>
    public event Action? McpServerRequested;

    [RelayCommand]
    public void OpenMcpServer() => McpServerRequested?.Invoke();

    /// <summary>Pede a janela da sincronização entre computadores (ADR-061).</summary>
    public event Action? SyncRequested;

    [RelayCommand]
    public void OpenSync() => SyncRequested?.Invoke();

    /// <summary>Pede a janela "Máquinas": os computadores da conta e o controle remoto (ADR-087).</summary>
    public event Action? MachinesRequested;

    [RelayCommand]
    public void OpenMachines() => MachinesRequested?.Invoke();

    /// <summary>Pede a janela "Relatório de horas": por dia, mês e ano (ADR-097).</summary>
    public event Action? HoursReportRequested;

    [RelayCommand]
    public void OpenHoursReport() => HoursReportRequested?.Invoke();

    /// <summary>
    /// A lista acabou de recarregar — depois de qualquer mudança, daqui ou de
    /// fora, e no refresh periódico. O relatório de horas aberto acompanha.
    /// </summary>
    public event Action? BoardLoaded;

    /// <summary>
    /// A bolinha da sincronização no cabeçalho (ADR-063). Atribuída pelo app
    /// depois de montar a janela; nula, ela não aparece.
    /// </summary>
    [ObservableProperty]
    private SyncIndicatorViewModel? _syncIndicator;

    /// <summary>Pede a janela de sons dos avisos do agente (ADR-042).</summary>
    public event Action? SoundsRequested;

    [RelayCommand]
    public void OpenSounds() => SoundsRequested?.Invoke();

    /// <summary>
    /// O código que está rodando (ADR-044). Configurável só para o teste: em
    /// produção é sempre o do próprio assembly.
    /// </summary>
    public AppVersion Version { get; init; } = AppVersion.Current;

    /// <summary>A última linha do menu ☰: <c>MyTaskApp 1.1.0 · a82f91c · 2026-10-02</c>.</summary>
    public string VersionLabel => $"MyTaskApp {Version.Display}";

    /// <summary>
    /// "Qual versão você tem?" é a primeira pergunta de todo relato de problema.
    /// Copiar leva o SHA inteiro, que aponta o commit sem margem de dúvida.
    /// </summary>
    [RelayCommand]
    public async Task CopyVersionAsync()
    {
        var copied = await TryAsync(
            () => clipboard.WriteAsync(Version.Details),
            "Não foi possível copiar a versão.");

        if (copied)
        {
            StatusMessage = "Versão copiada.";
        }
    }

    /// <summary>
    /// Prepara o seletor de etiquetas da linha. A lista é lida a cada abertura,
    /// e não junto com o quadro: ela só interessa a quem abriu o seletor, e
    /// assim uma etiqueta criada agora mesmo já aparece.
    /// </summary>
    [RelayCommand]
    public async Task OpenTagPickerAsync(TaskTagsViewModel tags, CancellationToken cancellationToken)
    {
        IsPickingTags = true;

        tags.IsLoading = true;
        tags.ErrorMessage = null;

        try
        {
            var all = await runner.RunAsync<GetTagsHandler, IReadOnlyList<TagRow>>(
                (handler, token) => handler.HandleAsync(new GetTags(), token),
                cancellationToken);

            tags.ShowOptions(all);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "TagPickerLoadFailed");
            tags.ErrorMessage = "Não foi possível carregar as etiquetas.";
        }
        finally
        {
            tags.IsLoading = false;
        }
    }

    /// <summary>
    /// A janela "Etiquetas…" mudou alguma coisa. As etiquetas da captura ficam
    /// marcadas de uma captura para a outra, então uma delas pode ter sido
    /// excluída ou renomeada: sem reler, a próxima captura seria recusada por
    /// uma etiqueta que o usuário nem vê mais que sumiu.
    /// </summary>
    public async Task RefreshCaptureTagsAsync(CancellationToken cancellationToken)
    {
        if (!CaptureTags.HasTags)
        {
            return;
        }

        try
        {
            var all = await runner.RunAsync<GetTagsHandler, IReadOnlyList<TagRow>>(
                (handler, token) => handler.HandleAsync(new GetTags(), token),
                cancellationToken);

            CaptureTags.ShowOptions(all);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Sem estrago: a captura ainda valida as etiquetas e explica se
            // alguma não existir mais.
            logger.LogError(exception, "CaptureTagsRefreshFailed");
        }
    }

    /// <summary>
    /// Fechou o seletor. As bolinhas já estão certas na tela; a recarga é para o
    /// quadro guardado concordar com elas, porque é dele que a lista se remonta
    /// ao esconder as concluídas ou depois de um arrasto.
    /// </summary>
    [RelayCommand]
    public async Task CloseTagPickerAsync(TaskTagsViewModel tags, CancellationToken cancellationToken)
    {
        IsPickingTags = false;

        // O rascunho da captura não gravou nada: não há o que recarregar.
        if (tags.HasChanged && !tags.IsDraft)
        {
            await LoadAsync(cancellationToken);
        }
    }

    /// <summary>Marca ou desmarca uma etiqueta no seletor. O seletor continua aberto.</summary>
    [RelayCommand]
    public async Task ToggleTagAsync(TagOptionViewModel option, CancellationToken cancellationToken)
    {
        var saved = await SaveTagsAsync(
            option.Owner,
            option.Owner.Toggled(option.Tag.Id),
            cancellationToken);

        if (!saved)
        {
            option.Resync();
        }
    }

    /// <summary>O "×" de uma pílula: tira a etiqueta sem passar pela lista.</summary>
    [RelayCommand]
    public async Task RemoveTagAsync(TagChipViewModel chip, CancellationToken cancellationToken)
    {
        if (chip.Owner is not { } owner)
        {
            return;
        }

        await SaveTagsAsync(owner, owner.Toggled(chip.Id), cancellationToken);
    }

    // ---------------------------------------------------------------------
    // Ações rápidas da linha (ADR-045): o Jira e o ambiente a um clique do
    // menu, sem abrir a tarefa — é o que torna a troca de contexto barata.
    // ---------------------------------------------------------------------

    /// <summary>"Abrir no Jira": o link do retrato, sem consultar nada.</summary>
    [RelayCommand]
    public async Task OpenIssueAsync(TaskRowViewModel row)
    {
        if (row.External is not { } link || shell is null || !Uri.TryCreate(link.Url, UriKind.Absolute, out var uri))
        {
            return;
        }

        if (!await shell.OpenUriAsync(uri))
        {
            ErrorMessage = "Não foi possível abrir o navegador.";
        }
    }

    [RelayCommand]
    public Task CopyIssueKeyAsync(TaskRowViewModel row) => CopyAsync(row.External?.Id, "Chave copiada.");

    [RelayCommand]
    public Task CopyIssueUrlAsync(TaskRowViewModel row) => CopyAsync(row.External?.Url, "Link do Jira copiado.");

    /// <summary>
    /// O nome da branch: a do worktree, se a tarefa já tem um; senão, a que a
    /// convenção dá para a issue (<c>bug/GAECO-1234</c>).
    /// </summary>
    [RelayCommand]
    public async Task CopyBranchNameAsync(TaskRowViewModel row)
    {
        var branch = row.Worktree.Worktrees.FirstOrDefault()?.Branch;

        if (branch is null && row.HasIssue)
        {
            try
            {
                var context = await runner.RunAsync<GetTaskExternalContextHandler, TaskExternalContext>(
                    (handler, token) => handler.HandleAsync(new GetTaskExternalContext(row.TaskId), token));

                branch = context.SuggestedBranch;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "BranchNameLookupFailed {TaskId}", row.TaskId);
                ErrorMessage = "Não foi possível calcular o nome da branch.";
                return;
            }
        }

        await CopyAsync(branch, "Nome da branch copiado.");
    }

    /// <summary>"Abrir terminal": o terminal do sistema na pasta do worktree.</summary>
    [RelayCommand]
    public void OpenWorktreeTerminal(TaskWorktreeChoice choice)
    {
        if (shell is not null && !shell.OpenTerminal(choice.Worktree.WorktreePath))
        {
            ErrorMessage = "Não foi possível abrir o terminal nesta pasta.";
        }
    }

    /// <summary>"Abrir pasta do worktree": o gerenciador de arquivos do sistema.</summary>
    [RelayCommand]
    public async Task OpenWorktreeFolderAsync(TaskWorktreeChoice choice)
    {
        if (shell is not null && !await shell.OpenFolderAsync(choice.Worktree.WorktreePath))
        {
            ErrorMessage = $"A pasta {choice.Worktree.WorktreePath} não foi encontrada.";
        }
    }

    private async Task CopyAsync(string? text, string done)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var copied = await TryAsync(() => clipboard.WriteAsync(text), "Não foi possível copiar.");

        if (copied)
        {
            StatusMessage = done;
        }
    }

    /// <summary>
    /// Copia o título da linha para a área de transferência. Não recarrega o
    /// quadro depois: copiar não muda nada no banco.
    /// </summary>
    [RelayCommand]
    public async Task CopyTitleAsync(TaskRowViewModel row)
    {
        var copied = await TryAsync(
            () => clipboard.WriteAsync(row.Title),
            "Não foi possível copiar o texto.");

        if (!copied)
        {
            return;
        }

        StatusMessage = CopiedMessage;
    }

    /// <summary>
    /// O clique no selo "● Claude Code" da linha leva ao terminal daquela
    /// sessão, sem abrir a tarefa (ADR-030). É o mesmo caso de uso do botão
    /// "Abrir terminal do agente": nunca inicia um agente novo, e se o processo
    /// já acabou a sessão é encerrada e o selo some.
    /// </summary>
    /// <remarks>
    /// Com um agente por repositório (ADR-031), o selo de vários abre um menu
    /// e cada item chama <see cref="FocusAgentOfAsync"/>; este fica para o
    /// selo de um agente só.
    /// </remarks>
    [RelayCommand]
    public Task FocusAgentAsync(TaskRowViewModel row) =>
        FocusAsync(row.TaskId, row.Agents.Count == 1 ? row.Agents[0].DevelopmentId : null, row.AgentName);

    /// <summary>
    /// O clique no selo, antes de qualquer terminal: a borda da linha para de
    /// pulsar. Vale também para o selo de vários, que só abre o menu — o
    /// usuário já olhou para a pendência.
    /// </summary>
    public void SeeAgentAlerts(TaskRowViewModel row) => _seenAgentAlerts.UnionWith(row.SeeAgentAlerts());

    /// <summary>
    /// O Claude das outras máquinas mudou (ADR-103): as linhas na tela trocam o
    /// selo no lugar, sem consulta nova; as próximas já nascem com ele.
    /// </summary>
    public void ApplyRemoteClaude(IReadOnlyList<RemoteClaudeState> states)
    {
        _remoteClaude = states.ToLookup(state => state.TaskId);

        foreach (var row in Sections.SelectMany(section => section.Items))
        {
            row.ApplyRemoteAgents([.. _remoteClaude[row.TaskId]]);
            row.ApplySeenAgentAlerts(_seenAgentAlerts);
        }
    }

    /// <summary>
    /// O selo do Claude de outra máquina: segue o terminal de lá, ou abre a
    /// conversa. Sem o terminal remoto aceito lá, diz por que não segue.
    /// </summary>
    [RelayCommand]
    public async Task FollowRemoteAsync(RemoteClaudeState state)
    {
        ErrorMessage = null;
        StatusMessage = null;

        if (state.Kind == RemoteClaudeKind.Conversation)
        {
            if (conversations is null)
            {
                return;
            }

            if (await conversations.OpenRemoteAsync(state.DeviceId, state.DevelopmentId, state.SessionId, CancellationToken.None) is { } problem)
            {
                ErrorMessage = problem;
            }

            return;
        }

        if (!state.CanFollow || state.DevelopmentId is not { } developmentId)
        {
            StatusMessage = RemoteClaudeTexts.NotFollowable(state);
            return;
        }

        var title = Sections.SelectMany(section => section.Items).FirstOrDefault(row => row.TaskId == state.TaskId)?.Title ?? "Tarefa";

        if (remoteTerminals?.Show(new RemoteTerminalTarget(state.DeviceId, state.SessionId, state.TaskId, developmentId), $"{title} — terminal em {state.MachineName}") != true)
        {
            ErrorMessage = "Não foi possível abrir o terminal de longe agora.";
        }
    }

    /// <summary>Um item do menu do selo: o terminal do agente daquele repositório.</summary>
    [RelayCommand]
    public Task FocusAgentOfAsync(TaskAgentViewModel agent) =>
        FocusAsync(agent.Row.TaskId, agent.DevelopmentId, agent.AgentName);

    private async Task FocusAsync(Guid taskId, Guid? developmentId, string? agentName)
    {
        AgentFocusResult? result = null;

        var reached = await TryAsync(
            async () => result = await runner.RunAsync<FocusAgentSessionHandler, AgentFocusResult>(
                (handler, token) => handler.HandleAsync(new FocusAgentSession(taskId, developmentId), token),
                CancellationToken.None),
            "Não foi possível trazer o terminal para a frente.");

        if (!reached || result!.Focused)
        {
            return;
        }

        // A conversa sem terminal (ADR-092) não tem janela: o selo leva à conversa.
        if (result.Session.IsHeadless && conversations is not null && developmentId is { } managedIn)
        {
            if (await conversations.OpenAsync(managedIn, result.Session.SessionId, CancellationToken.None) is { } problem)
            {
                ErrorMessage = problem;
            }

            return;
        }

        if (result.Session.IsActive)
        {
            ErrorMessage =
                $"Não foi possível localizar a janela do terminal do {agentName}. Procure-a na barra de tarefas.";
            return;
        }

        // Recarrega antes de avisar: o selo desta linha estava mentindo, e a
        // recarga limpa o aviso — feita depois, apagaria a explicação.
        await LoadAsync(CancellationToken.None);
        StatusMessage = $"O {agentName} desta tarefa já foi encerrado.";
    }

    /// <summary>
    /// "Abrir Claude Code" do menu da linha, com um ambiente só (ADR-036). Com
    /// mais de um, a view pergunta qual e chama <see cref="StartAgentInAsync"/>.
    /// </summary>
    [RelayCommand]
    public Task StartAgentAsync(TaskRowViewModel row) =>
        row.WorktreeChoices.Count == 1 ? StartAgentInAsync(row.WorktreeChoices[0]) : Task.CompletedTask;

    /// <summary>
    /// Abre o agente no ambiente escolhido — o mesmo caso de uso do card da aba
    /// Desenvolvimento, com os parâmetros salvos. Se o ambiente já tem agente,
    /// traz o terminal dele: abrir outro seria recusado (um por ambiente).
    /// </summary>
    [RelayCommand]
    public async Task StartAgentInAsync(TaskWorktreeChoice choice)
    {
        var row = choice.Row;
        var worktree = choice.Worktree;

        if (choice.RunningAgent is { } running)
        {
            await FocusAsync(row.TaskId, running.DevelopmentId, running.AgentName);
            return;
        }

        AgentSessionView? session = null;

        var started = await TryAsync(
            async () => session = await runner.RunAsync<OpenAgentSessionHandler, AgentSessionView>(
                (handler, token) => handler.HandleAsync(new OpenAgentSession(new StartAgentSession(row.TaskId, worktree.DevelopmentId)), token),
                CancellationToken.None),
            "Não foi possível abrir o Claude Code.");

        if (!started)
        {
            return;
        }

        if (!session!.IsActive)
        {
            ErrorMessage = session.FailureReason
                ?? $"O {session.ProviderName} encerrou logo ao abrir.";
            return;
        }

        // A recarga acende o selo; a mensagem vem depois, senão ela a apagaria.
        await LoadAsync(CancellationToken.None);
        StatusMessage = $"{session.ProviderName} aberto em {worktree.RepositoryName} · {worktree.Branch}.";
    }

    /// <summary>
    /// Arquiva o checklist da linha (§1). Sem caixa de confirmacao de
    /// proposito: arquivar nao perde nada e e desfeito em dois cliques na area
    /// de arquivados — perguntar aqui so treinaria o usuario a confirmar sem ler,
    /// o que encareceria a pergunta que realmente importa, a da exclusao.
    /// </summary>
    [RelayCommand]
    public async Task ArchiveAsync(TaskRowViewModel row, CancellationToken cancellationToken)
    {
        var archived = await TryAsync(
            () => runner.RunAsync<ArchiveChecklistHandler>(
                (handler, token) => handler.HandleAsync(new ArchiveChecklist(row.TaskId), token),
                cancellationToken),
            "Não foi possível arquivar este checklist.");

        if (!archived)
        {
            return;
        }

        // A mensagem vem depois da recarga: LoadAsync passa pelo mesmo TryAsync,
        // que limpa o status ao comecar.
        await LoadAsync(cancellationToken);
        StatusMessage = "Checklist arquivado com sucesso.";
    }

    /// <summary>
    /// Os lugares que o menu "Onde aparece" oferece para a linha (ADR-062): este
    /// computador, todos, e cada outro computador da conta. O atual vem marcado.
    /// </summary>
    public IReadOnlyList<PlacementChoice> PlacementChoices(TaskRowViewModel row) =>
        [
            .. PlacementOptions.For(placements, row.Placement)
                .Select(option => new PlacementChoice(row, option.Label, option.Placement, option.IsCurrent)),
        ];

    /// <summary>
    /// Leva a tarefa para outro computador, para todos, ou de volta para este
    /// (ADR-062). Saindo da lista daqui, a mensagem oferece desfazer.
    /// </summary>
    [RelayCommand]
    public async Task PlaceAsync(PlacementChoice choice, CancellationToken cancellationToken)
    {
        if (choice.IsCurrent)
        {
            return;
        }

        PlaceResult? result = null;

        var placed = await TryAsync(
            async () => result = await runner.RunAsync<PlaceTaskHandler, PlaceResult>(
                (handler, token) => handler.HandleAsync(new PlaceTask(choice.Row.TaskId, choice.Placement), token),
                cancellationToken),
            "Não foi possível mudar onde a tarefa aparece.");

        if (!placed)
        {
            return;
        }

        await LoadAsync(cancellationToken);

        StatusMessage = result!.LeftThisComputer
            ? $"Enviada para {result.Destination}."
            : $"Agora aparece em {result.Destination}.";

        _undoPlacement = result.Previous is { } previous ? (choice.Row.TaskId, previous) : null;
        CanUndoPlacement = _undoPlacement is not null;
    }

    /// <summary>Volta a tarefa para onde estava antes do último envio.</summary>
    [RelayCommand]
    public async Task UndoPlaceAsync(CancellationToken cancellationToken)
    {
        if (_undoPlacement is not { } undo)
        {
            return;
        }

        var undone = await TryAsync(
            () => runner.RunAsync<PlaceTaskHandler, PlaceResult>(
                (handler, token) => handler.HandleAsync(new PlaceTask(undo.TaskId, undo.Placement), token),
                cancellationToken),
            "Não foi possível desfazer.");

        if (undone)
        {
            await LoadAsync(cancellationToken);
        }
    }

    partial void OnStatusMessageChanged(string? value)
    {
        // Qualquer mensagem nova encerra o "Desfazer" da anterior.
        if (CanUndoPlacement)
        {
            _undoPlacement = null;
            CanUndoPlacement = false;
        }
    }

    /// <summary>
    /// "Chegou 1 tarefa de Notebook." quando aparece no quadro uma tarefa que
    /// ainda não tinha sido vista chegando (ADR-062). Só as novas: o refresh de
    /// 60 s não repete o aviso.
    /// </summary>
    private void AnnounceArrivals(TodayBoard board)
    {
        var fresh = board.Arrived.Where(task => _announcedArrivals.Add(task.TaskId)).ToList();

        // A primeira carga só aprende o que já estava lá: abrir o app não é "chegou agora".
        if (!_arrivalsPrimed)
        {
            _arrivalsPrimed = true;
            return;
        }

        if (fresh.Count == 0)
        {
            return;
        }

        var from = fresh
            .Select(task => task.ReceivedFromDeviceId is { } id ? placements?.NicknameOf(id) : null)
            .Distinct()
            .ToList();

        var origin = from is [{ } single] ? $" de {single}" : " de outro computador";

        StatusMessage = fresh.Count == 1
            ? $"Chegou 1 tarefa{origin}."
            : $"Chegaram {fresh.Count} tarefas{origin}.";
    }

    private readonly HashSet<Guid> _announcedArrivals = [];

    private bool _arrivalsPrimed;

    private string DeviceName(DevicePlacement placement) =>
        placements?.Describe(placement) ?? DevicePlacementState.UnknownComputer;

    /// <summary>
    /// O selo de lugar da linha (ADR-062). A compartilhada mostra sempre, porque
    /// mexer nela muda nos dois computadores. A de outro computador só aparece
    /// quando o seletor mostra mais do que este, e então diz qual. A daqui não
    /// precisa dizer nada, a não ser em "Todos".
    /// </summary>
    private string? PlacementLabel(DevicePlacement? placement)
    {
        // Sem outro computador na conta não há o que separar, nem o que dizer.
        if (placements is not { HasOtherComputers: true } || placement is null)
        {
            return null;
        }

        if (placement.IsEverywhere)
        {
            return "⇄ todos os computadores";
        }

        if (placements.IsHere(placement.DeviceId))
        {
            return Devices.View.Kind == Application.Devices.DeviceViewKind.All ? "este computador" : null;
        }

        return $"→ {DeviceName(placement)}";
    }

    private string? ArrivalLabel(TodayTask task) =>
        task.ReceivedAt is null
            ? null
            : task.ReceivedFromDeviceId is { } from && placements?.NicknameOf(from) is { } nickname
                ? $"Chegou de {nickname}"
                : "Chegou de outro computador";

    /// <summary>
    /// Manda para a lixeira (§4). O prazo exibido na confirmacao e lido do banco
    /// na hora: uma mensagem com "30 dias" fixo mentiria para quem mudou a
    /// configuracao.
    /// </summary>
    [RelayCommand]
    public async Task MoveToTrashAsync(TaskRowViewModel row, CancellationToken cancellationToken)
    {
        DataRetentionPolicy? retention = null;

        var read = await TryAsync(
            async () => retention = await runner
                .RunAsync<GetDataRetentionSettingsHandler, DataRetentionPolicy>(
                    (handler, token) => handler.HandleAsync(
                        new GetDataRetentionSettings(), token),
                    cancellationToken),
            "Não foi possível verificar o prazo da lixeira.");

        if (!read)
        {
            return;
        }

        var confirmed = await confirmation.AskAsync(
            DataManagementViewModel.TrashPrompt(row.Title, retention!.TrashRetentionDays));

        if (!confirmed)
        {
            return;
        }

        var moved = await TryAsync(
            () => runner.RunAsync<MoveChecklistToTrashHandler>(
                (handler, token) => handler.HandleAsync(
                    new MoveChecklistToTrash(row.TaskId), token),
                cancellationToken),
            "Não foi possível mover este checklist para a lixeira.");

        if (!moved)
        {
            return;
        }

        await LoadAsync(cancellationToken);
        StatusMessage = "Checklist movido para a lixeira.";
    }

    /// <summary>
    /// Grava a nova ordem da seção (§9, ADR-022). A view já moveu a linha antes
    /// de chamar — aqui só se persiste o resultado.
    /// </summary>
    /// <remarks>
    /// Atualização otimista, e sem recarregar: a coleção já se moveu e o item
    /// ainda está pousando na tela, então um <see cref="LoadAsync"/> recriaria
    /// todos os <see cref="TaskRowViewModel"/> no meio da animação. Se a
    /// gravação falhar, o movimento é desfeito e a mensagem aparece — e
    /// recarregar ali apagaria a mensagem no mesmo gesto que a produziu.
    /// </remarks>
    [RelayCommand]
    public async Task ReorderAsync(SectionReorder move, CancellationToken cancellationToken)
    {
        var ids = move.Section.Items.Select(row => row.OccurrenceId).ToList();

        var saved = await TryAsync(
            () => runner.RunAsync<ReorderOccurrencesHandler>(
                (handler, token) => handler.HandleAsync(new ReorderOccurrences(ids), token),
                cancellationToken),
            "Não foi possível salvar a nova ordem.");

        if (!saved)
        {
            move.Section.Move(move.To, move.From);
            return;
        }

        // O quadro guardado precisa concordar com a tela: ShowSections remonta a
        // lista a partir dele quando o painel é fixado.
        _board = WithSection(_board, move.Section);
    }

    /// <summary>
    /// Devolve o quadro com a seção informada na ordem em que ela está na tela.
    /// CONCLUÍDAS não entra: lá a ordem é a da conclusão e não a da mão.
    /// </summary>
    private static TodayBoard? WithSection(TodayBoard? board, TodaySectionViewModel section)
    {
        if (board is null)
        {
            return null;
        }

        IReadOnlyList<TodayTask> Reordered() => [.. section.Items.Select(row => row.Source)];

        return section.Section switch
        {
            TodaySection.Overdue => board with { Overdue = Reordered() },
            TodaySection.Now => board with { Now = Reordered() },
            TodaySection.Today => board with { Today = Reordered() },
            TodaySection.Unscheduled => board with { Unscheduled = Reordered() },
            _ => board,
        };
    }

    /// <summary>Começa a refrescar o quadro sozinho. Chamado pelo composition root.</summary>
    public void StartAutoRefresh()
    {
        _refresh ??= timeProvider.CreateTimer(
            _ => Dispatcher.UIThread.Post(() =>
            {
                if (!IsPickingTags)
                {
                    _ = LoadAsync(CancellationToken.None);
                }
            }),
            state: null,
            dueTime: RefreshEvery,
            period: RefreshEvery);
    }

    public void Dispose()
    {
        _refresh?.Dispose();
        _refresh = null;
        _tagSaves.Dispose();

        if (_ownsActiveTimer)
        {
            ActiveTimer.Dispose();
        }
    }

    // ---------------------------------------------------------------------
    // Cronômetro (ADR-052). A tela só pede: um cronômetro no app inteiro é
    // regra da Application, que relê o banco. A pergunta de troca é daqui
    // porque é conversa com o usuário, mas o caso de uso recusa a troca não
    // confirmada mesmo que a tela esqueça de perguntar.
    // ---------------------------------------------------------------------

    /// <summary>▶ ou ⏹ na linha.</summary>
    [RelayCommand]
    public async Task ToggleTimerAsync(TaskRowViewModel row, CancellationToken cancellationToken)
    {
        if (row.IsTiming)
        {
            await StopTimerAsync(row.OccurrenceId, cancellationToken);
            return;
        }

        if (!row.CanToggleTimer)
        {
            return;
        }

        await StartTimerAsync(row.OccurrenceId, row.Title, cancellationToken);
    }

    /// <summary>⏹ na faixa: para o que corre, esteja a linha na tela ou não.</summary>
    [RelayCommand]
    public async Task StopActiveTimerAsync(CancellationToken cancellationToken)
    {
        if (ActiveTimer.OccurrenceId is { } occurrenceId)
        {
            await StopTimerAsync(occurrenceId, cancellationToken);
        }
    }

    /// <summary>O título na faixa abre a tarefa, quando ela está no quadro.</summary>
    [RelayCommand]
    public void OpenActiveTimerTask()
    {
        if (ActiveTimerRow is { } row)
        {
            OpenNotes(row);
        }
    }

    /// <summary>
    /// Inicia o cronômetro de uma tarefa, perguntando antes se outra está correndo.
    /// Público para a aba "Tempo" usar o mesmo caminho e a mesma pergunta.
    /// </summary>
    /// <returns><c>true</c> quando o cronômetro ficou correndo nesta tarefa.</returns>
    public async Task<bool> StartTimerAsync(Guid occurrenceId, string title, CancellationToken cancellationToken)
    {
        ActiveTimerView? running = null;

        // Relido do banco: o quadro na tela pode ter até um minuto.
        var read = await TryAsync(
            async () => running = await runner.RunAsync<GetActiveTimerHandler, ActiveTimerView?>(
                (handler, token) => handler.HandleAsync(token),
                cancellationToken),
            "Não foi possível verificar o cronômetro.");

        if (!read)
        {
            return false;
        }

        var replace = false;

        if (running is not null && running.OccurrenceId != occurrenceId)
        {
            if (!await confirmation.AskAsync(SwitchTimerPrompt(running.TaskTitle, title)))
            {
                return false;
            }

            replace = true;
        }

        var started = await TryAsync(
            () => runner.RunAsync<StartTimerHandler, ActiveTimerView>(
                (handler, token) => handler.HandleAsync(new StartTimer(occurrenceId, replace), token),
                cancellationToken),
            "Não foi possível iniciar o cronômetro.");

        if (started)
        {
            await LoadAsync(cancellationToken);
        }

        return started;
    }

    /// <summary>Para o cronômetro desta tarefa. Público pelo mesmo motivo de <see cref="StartTimerAsync"/>.</summary>
    public async Task<bool> StopTimerAsync(Guid occurrenceId, CancellationToken cancellationToken)
    {
        var stopped = await TryAsync(
            () => runner.RunAsync<StopTimerHandler>(
                (handler, token) => handler.HandleAsync(new StopTimer(occurrenceId), token),
                cancellationToken),
            "Não foi possível parar o cronômetro.");

        if (stopped)
        {
            await LoadAsync(cancellationToken);
        }

        return stopped;
    }

    /// <summary>
    /// "Parar e iniciar": a troca de tarefa diz as duas, pelo nome. O foco nasce
    /// em Cancelar (<see cref="ConfirmWindow"/>): o Enter reflexo não pode parar
    /// o trabalho de ninguém.
    /// </summary>
    public static ConfirmationRequest SwitchTimerPrompt(string runningTitle, string nextTitle) =>
        new(
            "Trocar de tarefa?",
            $"Você está trabalhando em:{Environment.NewLine}{Environment.NewLine}\"{runningTitle}\"{Environment.NewLine}{Environment.NewLine}"
            + $"Deseja parar essa tarefa e iniciar:{Environment.NewLine}{Environment.NewLine}\"{nextTitle}\"?",
            "Parar e iniciar");

    /// <summary>
    /// "Lançar horas › 30 min" no menu da linha: o período que acabou agora, num
    /// clique, sem abrir a tarefa. Termina no minuto de agora e começa a duração
    /// antes — se for antes da meia-noite, começa ontem. Sobreposição e o resto
    /// são regra do caso de uso, e a recusa vira a mensagem da tela.
    /// </summary>
    [RelayCommand]
    public async Task LogRecentTimeAsync(RecentTimeRequest request, CancellationToken cancellationToken)
    {
        if (userClock is null)
        {
            return;
        }

        var end = userClock.Today.ToDateTime(userClock.CurrentTime);
        end = end.AddTicks(-(end.Ticks % TimeSpan.TicksPerMinute));
        var start = end - request.Duration;

        var logged = await TryAsync(
            () => runner.RunAsync<AddTimeEntryHandler, Guid>(
                (handler, token) => handler.HandleAsync(
                    new AddTimeEntry(
                        request.Row.OccurrenceId,
                        DateOnly.FromDateTime(start),
                        TimeOnly.FromDateTime(start),
                        DateOnly.FromDateTime(end),
                        TimeOnly.FromDateTime(end),
                        Note: null),
                    token),
                cancellationToken),
            "Não foi possível lançar o tempo desta tarefa.");

        if (logged)
        {
            await LoadAsync(cancellationToken);
            StatusMessage = LoggedMessage(start, end, userClock.Today);
        }
    }

    /// <summary>
    /// "Lançar horas › Outro período…": o mesmo diálogo do "+ Adicionar tempo"
    /// da aba Tempo, aberto direto da lista.
    /// </summary>
    [RelayCommand]
    public async Task AddTimeEntryAsync(TaskRowViewModel row, CancellationToken cancellationToken)
    {
        if (userClock is null || timeEntryEditor is null)
        {
            return;
        }

        TimeEntryDraft? added = null;

        var saved = await timeEntryEditor.EditAsync(TimeEntryEditorRequest.NewEntry(
            userClock,
            (draft, token) =>
            {
                added = draft;
                return SaveTimeEntryAsync(row.OccurrenceId, draft, token);
            }));

        if (saved && added is not null)
        {
            await LoadAsync(cancellationToken);
            StatusMessage = LoggedMessage(
                added.StartDate.ToDateTime(added.StartTime),
                added.EndDate.ToDateTime(added.EndTime),
                userClock.Today);
        }
    }

    /// <summary>"30min lançados (14:00 → 14:30)." — com o dia quando não é hoje.</summary>
    public static string LoggedMessage(DateTime start, DateTime end, DateOnly today)
    {
        var day = DateOnly.FromDateTime(start) == today
            ? string.Empty
            : start.ToString("dd/MM ", CultureInfo.InvariantCulture);

        return $"{WorkTimeFormatter.Duration(end - start)} lançados ({day}{WallClockInput.Format(TimeOnly.FromDateTime(start))} → {WallClockInput.Format(TimeOnly.FromDateTime(end))}).";
    }

    /// <summary>A gravação do diálogo: a mensagem do domínio volta para ele, que fica aberto.</summary>
    private async Task<string?> SaveTimeEntryAsync(Guid occurrenceId, TimeEntryDraft draft, CancellationToken cancellationToken)
    {
        try
        {
            await runner.RunAsync<AddTimeEntryHandler, Guid>(
                (handler, token) => handler.HandleAsync(
                    new AddTimeEntry(occurrenceId, draft.StartDate, draft.StartTime, draft.EndDate, draft.EndTime, draft.Note),
                    token),
                cancellationToken);

            return null;
        }
        catch (DomainException exception)
        {
            return exception.Message;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "TimeEntrySaveFailed {OccurrenceId}", occurrenceId);
            return "Não foi possível salvar este período.";
        }
    }

    [RelayCommand]
    public async Task ToggleAsync(TaskRowViewModel row, CancellationToken cancellationToken)
    {
        var completing = !row.IsCompleted;

        var changed = await TryAsync(
            () => row.IsCompleted
                ? runner.RunAsync<ReopenOccurrenceHandler>(
                    (handler, token) => handler.HandleAsync(new ReopenOccurrence(row.OccurrenceId), token),
                    cancellationToken)
                : runner.RunAsync<CompleteOccurrenceHandler>(
                    (handler, token) => handler.HandleAsync(new CompleteOccurrence(row.OccurrenceId), token),
                    cancellationToken),
            "Não foi possível atualizar a tarefa.");

        // Só recarrega se deu certo: recarregar depois de falhar apagaria a
        // mensagem de erro antes de o usuário lê-la.
        if (!changed)
        {
            return;
        }

        await LoadAsync(cancellationToken);

        if (completing && row.Worktree.HasWorktree)
        {
            await OfferWorktreeRemovalAsync(row, cancellationToken);
        }
    }

    /// <summary>
    /// Tarefa concluída com worktree: remover agora? (ADR-034). A pergunta vem
    /// depois de concluir, e nunca no lugar: concluir não pode depender de o Git
    /// responder. "Manter" deixa a bolinha acesa na linha concluída.
    /// </summary>
    private async Task OfferWorktreeRemovalAsync(TaskRowViewModel row, CancellationToken cancellationToken)
    {
        var worktrees = row.Worktree.Worktrees;

        // Confere de novo: a pergunta tem de contar o que existe agora, e não o
        // que existia no último tique.
        var syncs = await ProbeWorktreesAsync(worktrees);

        if (!await confirmation.AskAsync(WorktreeRemovalPrompt(worktrees, syncs)))
        {
            return;
        }

        var failures = new List<string>();
        var removed = 0;

        IsBusy = true;

        try
        {
            foreach (var worktree in worktrees)
            {
                try
                {
                    await runner.RunAsync<RemoveWorktreeHandler, TaskDevelopmentView>(
                        (handler, token) => handler.HandleAsync(
                            new RemoveWorktree(row.TaskId, worktree.DevelopmentId), token),
                        cancellationToken);

                    removed++;
                }
                catch (DomainException exception)
                {
                    // Alteração não commitada, agente aberto, pasta presa: o
                    // handler já escreveu a mensagem para o usuário.
                    failures.Add($"{worktree.RepositoryName}: {exception.Message}");
                }
                catch (Exception exception)
                {
                    logger.LogError(exception, "WorktreeRemovalOnCompleteFailed {TaskId}", row.TaskId);
                    failures.Add($"{worktree.RepositoryName}: não foi possível remover o worktree.");
                }
            }
        }
        finally
        {
            IsBusy = false;
        }

        // A mensagem vem depois da recarga, que limpa as duas faixas ao começar.
        await LoadAsync(cancellationToken);

        if (failures.Count > 0)
        {
            ErrorMessage = string.Join(" ", failures) + " Abra a tarefa na aba Desenvolvimento para resolver.";
        }
        else
        {
            StatusMessage = removed == 1 ? "Worktree removido." : $"{removed} worktrees removidos.";
        }
    }

    /// <summary>
    /// O texto da pergunta. Alteração não commitada impede a remoção (o Git
    /// recusa); commit sem push não impede, mas só existe nesta máquina — as
    /// duas coisas precisam estar escritas antes do clique.
    /// </summary>
    public static ConfirmationRequest WorktreeRemovalPrompt(
        IReadOnlyList<TaskWorktree> worktrees,
        IReadOnlyDictionary<Guid, WorktreeSync> syncs)
    {
        var lines = new List<string>
        {
            worktrees.Count == 1
                ? "A tarefa foi concluída e ainda tem um worktree:"
                : $"A tarefa foi concluída e ainda tem {worktrees.Count} worktrees:",
            string.Empty,
        };

        foreach (var worktree in worktrees)
        {
            var sync = syncs.GetValueOrDefault(worktree.DevelopmentId);

            lines.Add($"• {worktree.RepositoryName} · {worktree.Branch} — {WorktreeLineViewModel.Describe(sync)}");
            lines.Add($"   {worktree.WorktreePath}");

            if (sync is { Changes: > 0 })
            {
                lines.Add(sync.Changes == 1
                    ? "   ⚠ Tem 1 alteração não commitada: este worktree não será removido."
                    : $"   ⚠ Tem {sync.Changes} alterações não commitadas: este worktree não será removido.");
            }

            if (sync is { Unpushed: > 0 })
            {
                lines.Add(sync.Unpushed == 1
                    ? "   ⚠ 1 commit ainda não foi enviado (push) e só existe nesta máquina."
                    : $"   ⚠ {sync.Unpushed} commits ainda não foram enviados (push) e só existem nesta máquina.");
            }
        }

        lines.Add(string.Empty);
        lines.Add("A pasta é apagada; a branch continua no repositório.");

        return new ConfirmationRequest(
            worktrees.Count == 1 ? "Remover o worktree desta tarefa?" : "Remover os worktrees desta tarefa?",
            string.Join(Environment.NewLine, lines),
            "Remover",
            IsIrreversible: true,
            CancelLabel: worktrees.Count == 1 ? "Manter worktree" : "Manter worktrees");
    }

    /// <summary>
    /// Pede ao Git as cores das bolinhas do quadro inteiro — inclusive das
    /// concluídas escondidas, para que mostrá-las não comece sem cor.
    /// </summary>
    private async Task RefreshWorktreesAsync()
    {
        if (_board is not { } board)
        {
            return;
        }

        var worktrees = new[] { board.Arrived, board.Overdue, board.Now, board.Today, board.Unscheduled, board.Completed }
            .SelectMany(tasks => tasks)
            .SelectMany(task => task.Worktrees ?? [])
            .DistinctBy(worktree => worktree.DevelopmentId)
            .ToList();

        var probe = ++_worktreeProbe;

        if (worktrees.Count == 0)
        {
            _worktreeSync.Clear();
            _worktreePullRequests.Clear();
            return;
        }

        var syncs = await ProbeWorktreesAsync(worktrees);

        if (probe != _worktreeProbe)
        {
            return;
        }

        if (syncs.Count > 0)
        {
            _worktreeSync.Clear();

            foreach (var (id, sync) in syncs)
            {
                _worktreeSync[id] = sync;
            }

            foreach (var row in Sections.SelectMany(section => section.Items))
            {
                row.Worktree.Apply(_worktreeSync);
            }
        }

        // Depois das cores: o GitHub é mais lento que o Git (ADR-047).
        var pullRequests = await FindWorktreePullRequestsAsync(worktrees);

        if (probe != _worktreeProbe || pullRequests is null)
        {
            return;
        }

        _worktreePullRequests.Clear();

        foreach (var (id, pullRequest) in pullRequests)
        {
            _worktreePullRequests[id] = pullRequest;
        }

        foreach (var row in Sections.SelectMany(section => section.Items))
        {
            row.Worktree.ApplyPullRequests(_worktreePullRequests);
        }
    }

    /// <summary>
    /// As PRs abertas dos worktrees, ou <c>null</c> quando a pergunta falhou —
    /// aí o que se sabia continua valendo. Nunca lança, como as cores.
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, PullRequestInfo>?> FindWorktreePullRequestsAsync(
        IReadOnlyList<TaskWorktree> worktrees)
    {
        try
        {
            return await runner.RunAsync<FindWorktreePullRequestsHandler, IReadOnlyDictionary<Guid, PullRequestInfo>>(
                (handler, token) => handler.HandleAsync(new FindWorktreePullRequests(worktrees), token),
                CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "WorktreePullRequestsFailed");
            return null;
        }
    }

    /// <summary>
    /// Nunca lança e nunca mexe nas faixas de erro: é um indicador, e o Git
    /// fora do ar não é motivo para interromper quem está usando a lista.
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, WorktreeSync>> ProbeWorktreesAsync(
        IReadOnlyList<TaskWorktree> worktrees)
    {
        try
        {
            var syncs = await runner.RunAsync<ProbeWorktreesHandler, IReadOnlyList<WorktreeSync>>(
                (handler, token) => handler.HandleAsync(new ProbeWorktrees(worktrees), token),
                CancellationToken.None);

            return syncs.ToDictionary(sync => sync.DevelopmentId);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "WorktreeProbeFailed");
            return new Dictionary<Guid, WorktreeSync>();
        }
    }

    private void Show(TodayBoard board)
    {
        _board = board;

        Title = $"HOJE — {board.Date.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)}";

        // Antes das seções: a linha que corre procura o relógio aqui. É também
        // o que restaura o cronômetro ao abrir o app — o primeiro quadro já vem
        // com o que o banco tem aberto (ADR-052).
        ActiveTimer.Show(board.ActiveTimer);

        ShowProgress(board);
        ShowSections(board);
    }

    /// <summary>
    /// Separado de <see cref="Show"/> porque o interruptor das concluídas
    /// remonta só a lista: o quadro na tela continua o mesmo, e recarregar
    /// apagaria a mensagem de erro que estivesse à vista.
    /// </summary>
    private void ShowSections(TodayBoard board)
    {
        Sections.Clear();

        // CHEGARAM (ADR-062): o que outro computador mandou para cá, no topo,
        // até ser aberto. Ordem de chegada, sem arrasto.
        AddSection("CHEGARAM DE OUTRO COMPUTADOR", TodaySection.Arrived, board.Arrived, isCompleted: false, fixedOrder: true);
        AddSection("ATRASADAS", TodaySection.Overdue, board.Overdue, isCompleted: false);
        AddSection("AGORA", TodaySection.Now, board.Now, isCompleted: false);
        AddSection("HOJE", TodaySection.Today, board.Today, isCompleted: false);

        // PRAZOS (ADR-050): ordenada pelo prazo, e não pela mão. O resumo do
        // §11 vai no próprio cabeçalho — uma linha, e não um painel.
        AddSection(
            board.DeadlineSummary.IsEmpty ? "PRAZOS" : $"PRAZOS · {board.DeadlineSummary.Label}",
            TodaySection.Deadlines,
            PressingDeadlinesOnly
                ? [.. board.Deadlines.Where(task => task.Deadline?.Severity >= DeadlineSeverity.Attention)]
                : board.Deadlines,
            isCompleted: false,
            fixedOrder: true);

        AddSection("SEM HORÁRIO", TodaySection.Unscheduled, board.Unscheduled, isCompleted: false);

        if (!HideCompleted)
        {
            AddSection("CONCLUÍDAS", TodaySection.Completed, board.Completed, isCompleted: true);
        }

        IsEmpty = Sections.Count == 0;

        ActiveTimerRow = ActiveTimer.OccurrenceId is { } timing
            ? Sections.SelectMany(section => section.Items).FirstOrDefault(row => row.OccurrenceId == timing)
            : null;

        // O cronômetro pode ter começado ou parado sem a linha mudar (nula antes e depois).
        OnPropertyChanged(nameof(IsActiveTimerOffBoard));

        // Pendência que sumiu do quadro (respondida, sessão fechada) não
        // precisa mais ser lembrada. Do quadro, e não das seções: esconder as
        // concluídas não pode fazer a borda delas voltar a pulsar.
        _seenAgentAlerts.IntersectWith(
            new[] { board.Arrived, board.Overdue, board.Now, board.Today, board.Deadlines, board.Unscheduled, board.Completed }
                .SelectMany(tasks => tasks)
                .SelectMany(task => (task.ActiveAgents ?? []).Select(agent => new AgentAlertKey(
                    task.TaskId, agent.DevelopmentId, agent.Activity, agent.ActivityChangedAt))
                    .Concat(TaskRowViewModel.RemoteAgentAlerts(task.TaskId, _remoteClaude[task.TaskId]))));

        // Sem as concluídas, terminar o dia esvazia a lista — e painel em
        // branco parece defeito, não dever cumprido.
        EmptyMessage = board.Completed.Count > 0 ? EverythingDone : NothingForToday;
    }

    partial void OnHideCompletedChanged(bool value)
    {
        if (_board is { } board)
        {
            ShowSections(board);
        }
    }

    partial void OnPressingDeadlinesOnlyChanged(bool value)
    {
        if (_board is { } board)
        {
            ShowSections(board);
        }
    }

    /// <summary>
    /// Os números vêm do próprio quadro: recontar aqui abriria espaço para a
    /// tela discordar do que o domínio classificou.
    /// </summary>
    private void ShowProgress(TodayBoard board)
    {
        TotalCount = board.TotalVisible;
        PendingCount = board.RemainingCount;
        CompletedCount = board.Completed.Count;

        ProgressValue = TotalCount == 0
            ? 0
            : CompletedCount * 100d / TotalCount;

        CountLabel = TotalCount == 0
            ? string.Empty
            : $"{CompletedCount}/{TotalCount}";

        ProgressLabel = TotalCount == 0
            ? string.Empty
            : $"{CompletedCount} de {TotalCount} concluídas";

        PendingLabel = PendingCount switch
        {
            0 => "Tudo em dia",
            1 => "1 tarefa pendente",
            _ => $"{PendingCount} tarefas pendentes",
        };

        PendingShortLabel = PendingCount switch
        {
            0 => "Tudo em dia",
            1 => "1 pendente",
            _ => $"{PendingCount} pendentes",
        };

        PendingChanged?.Invoke(PendingCount);
    }

    /// <summary>Seção vazia não vira cabeçalho solto na tela.</summary>
    /// <param name="fixedOrder">
    /// A seção tem ordem própria e não aceita arrasto, como PRAZOS. CONCLUÍDAS
    /// chega aqui pela outra porta, <paramref name="isCompleted"/>.
    /// </param>
    private void AddSection(
        string header,
        TodaySection section,
        IReadOnlyList<TodayTask> tasks,
        bool isCompleted,
        bool fixedOrder = false)
    {
        if (tasks.Count == 0)
        {
            return;
        }

        Sections.Add(new TodaySectionViewModel(
            header,
            section,
            tasks.Select(task =>
            {
                var row = new TaskRowViewModel(task, isCompleted, fixedOrder);
                row.ShowPlacement(PlacementLabel(task.Placement), ArrivalLabel(task));
                row.Worktree.Apply(_worktreeSync);
                row.Worktree.ApplyPullRequests(_worktreePullRequests);
                row.ApplyRemoteAgents([.. _remoteClaude[task.TaskId]]);
                row.ApplySeenAgentAlerts(_seenAgentAlerts);
                return row;
            }),

            // Concluída não reordena (ADR-022). A conta não olha a contagem de
            // propósito: a linha decide a alça por IsCompleted, e um segundo
            // critério aqui faria a seção de um item só mostrar uma alça que o
            // code-behind recusaria — desacordo silencioso entre os dois.
            canReorder: !isCompleted && !fixedOrder));
    }

    /// <summary>
    /// Mostra o conjunto novo antes de gravar e desfaz se a gravação falhar. O
    /// erro fica no seletor, que é para onde o usuário está olhando, e não na
    /// faixa do painel, escondida atrás dele.
    /// </summary>
    private async Task<bool> SaveTagsAsync(
        TaskTagsViewModel tags,
        IReadOnlyCollection<Guid> ids,
        CancellationToken cancellationToken)
    {
        var before = tags.SelectedIds;

        tags.ErrorMessage = null;
        tags.Apply(ids);

        if (tags.IsDraft)
        {
            return true;
        }

        await _tagSaves.WaitAsync(cancellationToken);

        try
        {
            await runner.RunAsync<SetTaskTagsHandler>(
                (handler, token) => handler.HandleAsync(new SetTaskTags(tags.TaskId, ids), token),
                cancellationToken);

            return true;
        }
        catch (DomainException exception)
        {
            tags.ErrorMessage = exception.Message;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "TaskTagsSaveFailed");
            tags.ErrorMessage = "Não foi possível salvar as etiquetas.";
        }
        finally
        {
            _tagSaves.Release();
        }

        tags.Apply(before);
        return false;
    }

    private Task<bool> TryAsync(Func<Task> operation, string fallbackMessage) =>
        new ScreenErrorPath(
            busy => IsBusy = busy,
            error => ErrorMessage = error,
            exception => logger.LogError(exception, "TodayScreenOperationFailed"),
            ClearStatus: () => StatusMessage = null)
        .TryAsync(operation, fallbackMessage);
}
