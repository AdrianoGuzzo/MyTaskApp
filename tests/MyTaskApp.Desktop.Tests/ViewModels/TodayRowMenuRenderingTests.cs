using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using MyTaskApp.Application.Planning;
using MyTaskApp.Desktop.ViewModels;
using MyTaskApp.Desktop.Views;
using MyTaskApp.Domain.External;
using MyTaskApp.Domain.Tasks;

namespace MyTaskApp.Desktop.Tests.ViewModels;

/// <summary>
/// O menu de ações secundárias da linha (§12). Vale o teste headless pelo mesmo
/// critério do checkbox: os comandos são ligados por um caminho com cast até o
/// <c>DataContext</c> do <c>UserControl</c>, <b>de dentro de um flyout</b> — se
/// esse caminho quebrar, o menu abre bonito e nenhum item faz nada, sem a build
/// reclamar de coisa alguma.
/// </summary>
public class TodayRowMenuRenderingTests
{
    private static readonly DateOnly Date = new(2026, 9, 21);

    private static TodayTask Row(string title, params TaskWorktree[] worktrees) =>
        new(Guid.CreateVersion7(), Guid.CreateVersion7(), title, TaskPriority.Normal, Date, null, false,
            Worktrees: worktrees.Length == 0 ? null : worktrees);

    private static TaskWorktree Worktree(string repository = "eco-core") =>
        new(Guid.CreateVersion7(), repository, "feature/x", "origin/main", $@"C:\Projects\{repository}-feature-x");

    private static async Task<MainWindow> ShowAsync(TodayBoard board)
    {
        var viewModel = new TodayViewModel(
            new FakeUseCaseRunner { Result = board },
            new FakeConfirmationDialog(),
            new FakeClipboardWriter(),
            TimeProvider.System,
            NullLogger<TodayViewModel>.Instance);

        await viewModel.LoadAsync(CancellationToken.None);

        var window = new MainWindow { DataContext = viewModel };
        window.Show();
        window.UpdateLayout();

        return window;
    }

    private static (Border Row, MenuFlyout Menu) RowMenuOf(Visual window)
    {
        var row = window.GetVisualDescendants()
            .OfType<Border>()
            .Single(border => border.ContextFlyout is MenuFlyout);

        return (row, (MenuFlyout)row.ContextFlyout!);
    }

    /// <summary>
    /// Os itens de um flyout só entram na árvore visual quando ele abre — e é
    /// só aí que os bindings de comando são avaliados. Sem abrir, o teste
    /// passaria sobre objetos que nunca foram ligados a nada.
    /// </summary>
    private static MenuFlyout OpenRowMenu(Visual window)
    {
        var (row, menu) = RowMenuOf(window);

        menu.ShowAt(row);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();

        return menu;
    }

    [AvaloniaFact]
    public async Task JiraStatus_FollowsThePersistedLinkOnReload()
    {
        var task = Row("Revisar cadastro");
        var runner = new FakeUseCaseRunner();
        var viewModel = new TodayViewModel(runner, new FakeConfirmationDialog(),
            new FakeClipboardWriter(), TimeProvider.System, NullLogger<TodayViewModel>.Instance);
        var window = new MainWindow { DataContext = viewModel };
        window.Show();

        async Task<TextBlock> ReloadAsync(ExternalLink? link)
        {
            runner.Result = new TodayBoard(Date, [], [], [task with { External = link }], [], []);
            await viewModel.LoadAsync(CancellationToken.None);
            window.UpdateLayout();
            return window.GetVisualDescendants().OfType<TextBlock>()
                .Single(text => text.Classes.Contains("rowIssueStatus"));
        }

        ExternalLink Link(string? status) => ExternalLink.Create(
            "Jira", "PROJ-123", task.Title, "https://jira.example.invalid/browse/PROJ-123",
            "Task", status, DateTimeOffset.UnixEpoch);

        var status = await ReloadAsync(Link("Em andamento"));
        status.IsEffectivelyVisible.Should().BeTrue();
        status.Text.Should().Be("Em andamento");

        status = await ReloadAsync(Link("Concluído"));
        status.IsEffectivelyVisible.Should().BeTrue();
        status.Text.Should().Be("Concluído");

        (await ReloadAsync(Link(null))).IsEffectivelyVisible.Should().BeFalse();
        (await ReloadAsync(null)).IsEffectivelyVisible.Should().BeFalse();
    }

    [AvaloniaFact]
    public async Task EachRow_CarriesTheSecondaryActionsMenu()
    {
        var window = await ShowAsync(new TodayBoard(Date, [], [], [Row("Fechar o mês")], [], []));

        // Aberto: o cabeçalho do prazo ("Definir"/"Alterar") é binding, e só
        // é avaliado quando o menu entra na árvore.
        var items = OpenRowMenu(window).Items.OfType<MenuItem>().ToList();

        items.Select(item => item.Header).Should().Equal(
            "Abrir no Jira ↗",
            "Copiar chave do Jira",
            "Copiar link do Jira",
            "Copiar nome da branch",
            "Lançar horas",
            "Definir prazo",
            "Remover prazo",
            "Abrir agente de IA",
            "Abrir terminal no worktree",
            "Abrir pasta do worktree",
            "Onde aparece…",
            "Arquivar",
            "Mover para a lixeira…");
    }

    /// <summary>
    /// "Abrir agente de IA" só existe para quem tem onde abrir: sem ambiente
    /// pronto, o item e o separador dele somem (ADR-036).
    /// </summary>
    [AvaloniaFact]
    public async Task StartAgent_OnlyShowsUpWhenTheTaskHasAnEnvironment()
    {
        var window = await ShowAsync(new TodayBoard(Date, [], [], [Row("Fechar o mês")], [], []));

        var menu = OpenRowMenu(window);

        menu.Items.OfType<MenuItem>().Single(item => item.Classes.Contains("startAgent")).IsVisible.Should().BeFalse();
        menu.Items.OfType<Separator>().First().IsVisible.Should().BeFalse();

        window = await ShowAsync(new TodayBoard(Date, [], [], [Row("Corrigir animais", Worktree())], [], []));

        menu = OpenRowMenu(window);

        menu.Items.OfType<MenuItem>().Single(item => item.Classes.Contains("startAgent")).IsVisible.Should().BeTrue();
        menu.Items.OfType<Separator>().First().IsVisible.Should().BeTrue();
    }

    [AvaloniaFact]
    public async Task EveryMenuItem_ResolvesItsCommandAndItsRow()
    {
        var window = await ShowAsync(new TodayBoard(Date, [], [], [Row("Fechar o mês")], [], []));

        // "Abrir agente de IA", o terminal e a pasta são clique de code-behind:
        // podem precisar perguntar o ambiente (ADR-036, ADR-045). O prazo e o
        // "Lançar horas" são submenus, conferidos nos testes seguintes. "Onde aparece…" monta as
        // escolhas com os computadores da conta, na hora (ADR-062).
        var items = OpenRowMenu(window).Items.OfType<MenuItem>()
            .Where(item => !item.Classes.Contains("startAgent")
                && !item.Classes.Contains("worktreeAction")
                && !item.Classes.Contains("deadline")
                && !item.Classes.Contains("logTime")
                && !item.Classes.Contains("placement"))
            .ToList();

        items.Should().NotBeEmpty().And.AllSatisfy(item =>
        {
            item.Command.Should().NotBeNull();
            item.CommandParameter.Should().BeOfType<TaskRowViewModel>();
        });
    }

    /// <summary>
    /// O submenu do prazo (ADR-050): os atalhos sabem a linha e o atalho, e o
    /// "Personalizado…" resolve o comando com a linha — o cast até o
    /// DataContext do UserControl é o fio que quebra sem avisar.
    /// </summary>
    [AvaloniaFact]
    public async Task TheDeadlineSubmenu_KnowsItsRowAndItsShortcuts()
    {
        var window = await ShowAsync(new TodayBoard(Date, [], [], [Row("Fechar o mês")], [], []));

        var deadline = OpenRowMenu(window).Items.OfType<MenuItem>()
            .Single(item => item.Classes.Contains("deadline"));
        var entries = deadline.Items.OfType<MenuItem>().ToList();

        deadline.IsVisible.Should().BeTrue();
        entries.Select(item => item.Header).Should().Equal(
            "Hoje", "Amanhã", "Final da semana", "Próxima semana", "Em 3 dias", "Em 1 semana", "Personalizado…");

        entries.Where(item => item.Tag is not null).Should().AllSatisfy(item =>
        {
            Enum.TryParse<MyTaskApp.Domain.Deadlines.DeadlineShortcut>((string)item.Tag!, out _).Should().BeTrue();
            item.DataContext.Should().BeOfType<TaskRowViewModel>();
        });

        var custom = entries.Single(item => item.Tag is null);
        custom.Command.Should().NotBeNull();
        custom.CommandParameter.Should().BeOfType<TaskRowViewModel>();
    }

    /// <summary>
    /// O submenu "Lançar horas" (ADR-052): cada atalho tem a linha e a duração
    /// em minutos, e o "Outro período…" resolve o comando com a linha.
    /// </summary>
    [AvaloniaFact]
    public async Task TheLogTimeSubmenu_KnowsItsRowAndItsDurations()
    {
        var window = await ShowAsync(new TodayBoard(Date, [], [], [Row("Fechar o mês")], [], []));

        var logTime = OpenRowMenu(window).Items.OfType<MenuItem>()
            .Single(item => item.Classes.Contains("logTime"));
        var entries = logTime.Items.OfType<MenuItem>().ToList();

        logTime.IsVisible.Should().BeTrue();
        entries.Select(item => item.Header).Should().Equal("15 min", "30 min", "1 h", "2 h", "Outro período…");
        entries.Where(item => item.Tag is not null).Select(item => int.Parse((string)item.Tag!, CultureInfo.InvariantCulture))
            .Should().Equal(15, 30, 60, 120);
        entries.Should().AllSatisfy(item => item.DataContext.Should().BeOfType<TaskRowViewModel>());

        var other = entries.Single(item => item.Tag is null);
        other.Command.Should().NotBeNull();
        other.CommandParameter.Should().BeOfType<TaskRowViewModel>();
    }

    /// <summary>
    /// O "⋯" abre o <c>ContextFlyout</c> da própria linha, e não um menu só
    /// dele: é isso que garante que clique direito e botão nunca ofereçam coisas
    /// diferentes.
    /// </summary>
    [AvaloniaFact]
    public async Task TheOverflowButton_HasNoMenuOfItsOwnToDriftFrom()
    {
        var window = await ShowAsync(new TodayBoard(Date, [], [], [Row("Fechar o mês")], [], []));

        var overflow = window.GetVisualDescendants()
            .OfType<Button>()
            .Single(button => button.Classes.Contains("rowMenu"));

        overflow.Flyout.Should().BeNull();
    }

    /// <summary>
    /// A confirmação do que foi feito compartilha o lugar da mensagem de erro,
    /// para o usuário sempre olhar para o mesmo ponto depois de agir.
    /// </summary>
    [AvaloniaFact]
    public async Task TheSuccessBanner_OnlyShowsUpWhenThereIsSomethingToSay()
    {
        var window = await ShowAsync(new TodayBoard(Date, [], [], [Row("Fechar o mês")], [], []));
        var viewModel = (TodayViewModel)window.DataContext!;

        bool BannerIsVisible() =>
            window.GetVisualDescendants()
                .OfType<TextBlock>()
                .Any(block => block.Text == "Checklist arquivado com sucesso.");

        BannerIsVisible().Should().BeFalse();

        viewModel.StatusMessage = "Checklist arquivado com sucesso.";
        window.UpdateLayout();

        BannerIsVisible().Should().BeTrue();
    }
}
