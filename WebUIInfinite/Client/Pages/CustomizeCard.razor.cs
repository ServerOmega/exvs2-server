using WebUIInfinite.Client.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using WebUIInfinite.Client.Command.CustomizeCard.Fill;
using WebUIInfinite.Client.Command.CustomizeCard.Save;
using WebUIInfinite.Client.Context.CustomizeCard;

namespace WebUIInfinite.Client.Pages;

public partial class CustomizeCard
{
    [Inject] private HttpClient CardLoginHttp { get; set; } = null!;   // fix2: saved-login check

    [Parameter]
    public string ChipId { get; set; } = string.Empty;
    [Parameter]
    public string AccessCode { get; set; } = string.Empty;
    
    [Inject]
    private IConfiguration Configuration { get; set; } = null!;

    [Inject]
    private IJSRuntime? JsRuntime { get; set; }
    
    private bool EnableImagePreview { get; set; } = false;
    private string? _errorMessage = null;
    
    private readonly List<BreadcrumbItem> _breadcrumbs = new();
    
    // Init Context
    private readonly CustomizeCardContext _customizeCardContext = new();
    private readonly ButtonStatusContext _buttonStatusContext = new();
    private readonly ProgressContext _progressContext = new();
    
    [Inject] private BasicProfileFiller _basicProfileFiller { get; set; } = null!;
    [Inject] private PlayerLevelProfileFiller _playerLevelProfileFiller { get; set; } = null!;
    [Inject] private NaviProfileFiller _naviProfileFiller { get; set; } = null!;
    
    [Inject] private MsSkillGroupAggregator _msSkillGroupAggregator { get; set; } = null!;
    [Inject] private FavouriteMobileSuitFiller _favouriteMobileSuitFiller { get; set; } = null!;
    [Inject] private MsAlternativeCostumeAggregator _msAlternativeCostumeAggregator { get; set; } = null!;
    [Inject] private MsAlternativeSkinAggregator _msAlternativeSkinAggregator { get; set; } = null!;
    [Inject] private CustomMessageGroupFiller _customMessageGroupFiller { get; set; } = null!;
    [Inject] private DefaultStickerSettingFiller _defaultStickerSettingFiller { get; set; } = null!;
    [Inject] private MobileSuitStickersSettingFiller _mobileSuitStickersSettingFiller { get; set; } = null!;
    // [Inject] private CpuTriadPartnerFiller _cpuTriadPartnerFiller { get; set; } = null!; // Triad CPU Partner disabled (Q1=B)
    [Inject] private TeamResponseFiller _teamResponseFiller { get; set; } = null!; // exvs2-lobbies: Teams tab re-enabled (online tag)
    [Inject] private GamepadConfigFiller _gamepadConfigFiller { get; set; } = null!;
    [Inject] private TrainingProfileFiller _trainingProfileFiller { get; set; } = null!;
    
    [Inject] private BasicProfileSaver _basicProfileSaver { get; set; } = null!;
    [Inject] private NaviProfileSaver _naviProfileSaver { get; set; } = null!;
    
    [Inject] private NaviCostumeSaver _naviCostumeSaver { get; set; } = null!;
    [Inject] private FavouriteMobileSuitSaver _favouriteMobileSuitSaver { get; set; } = null!;
    [Inject] private MsCostumeSaver _msCostumeSaver { get; set; } = null!;
    [Inject] private MsSkinSaver _msSkinSaver { get; set; } = null!;
    [Inject] private CustomMessageGroupSaver _customMessageGroupSaver { get; set; } = null!;
    [Inject] private DefaultStickerSettingSaver _defaultStickerSettingSaver { get; set; } = null!;
    [Inject] private MobileSuitStickerSettingsSaver _mobileSuitStickerSettingsSaver { get; set; } = null!;
    // [Inject] private CpuTriadPartnerSaver _cpuTriadPartnerSaver { get; set; } = null!; // Triad CPU Partner disabled (Q1=B)
    [Inject] private TeamSaver _teamSaver { get; set; } = null!;
    [Inject] private GamepadConfigSaver _gamepadConfigSaver { get; set; } = null!;
    [Inject] private TrainingProfileSaver _TrainingProfileSaver { get; set; } = null!;
    
    private bool _loading = true;

    // exvs2-lobbies 2026-11-15: Cards/Customize/{chip}?tab=teams&team={id} (Teams page / Friends list links) opens the
    // Teams tab at that team.
    private const string TeamsPanelId = "teams";
    [Inject] private NavigationManager Nav { get; set; } = null!;
    private MudTabs? _tabs;
    private bool _openTeamsTab;
    private bool _teamsTabOpened;
    private uint _focusTeamId;
    
    protected override async Task OnInitializedAsync()
    {
        await base.OnInitializedAsync();

        EnableImagePreview = Configuration.GetValue<bool>("EnableImagePreview");
        // Dedicated Edit Team / Teams list pages replaced the stacked Customize Teams tab.
        // Keep old ?tab=teams&team= bookmarks working by redirecting.
        var redirected = WebUIInfinite.Shared.Models.TagTeamLinks.RedirectFromCustomize(ChipId, new Uri(Nav.Uri).Query);
        if (redirected is not null)
        {
            Nav.NavigateTo(redirected, replace: true);
            return;
        }
        
        _breadcrumbs.Add(new BreadcrumbItem("Menu", href: $"Cards/SingularCardMenu/{ChipId}", disabled: false));

        AccessCode = await JsRuntime.InvokeAsync<string>("accessCode.get", ChipId);
        // fix2 2026-11-15: never send an access code with a chip id it does not belong to (500 "Card Profile is invalid")
        if (!string.IsNullOrEmpty(AccessCode) && !await CardLogin.Verify(CardLoginHttp, ChipId, AccessCode))
        {
            await JsRuntime.InvokeVoidAsync("accessCode.clear");
            AccessCode = string.Empty;
        }

        if (string.IsNullOrEmpty(AccessCode))
        {
            Snackbar.Add($"Invalid access code!", Severity.Error);
            return;
        }

        _customizeCardContext.AccessCode = AccessCode;
        _customizeCardContext.ChipId = ChipId;
        
        await _basicProfileFiller.Fill(_customizeCardContext);
        await _playerLevelProfileFiller.Fill(_customizeCardContext);
        await _naviProfileFiller.Fill(_customizeCardContext);
        await _msSkillGroupAggregator.Fill(_customizeCardContext);
        await _favouriteMobileSuitFiller.Fill(_customizeCardContext);
        await _msAlternativeCostumeAggregator.Fill(_customizeCardContext);
        await _msAlternativeSkinAggregator.Fill(_customizeCardContext);
        await _customMessageGroupFiller.Fill(_customizeCardContext);
        await _defaultStickerSettingFiller.Fill(_customizeCardContext);
        await _mobileSuitStickersSettingFiller.Fill(_customizeCardContext);
        // await _cpuTriadPartnerFiller.Fill(_customizeCardContext); // Triad CPU Partner disabled (Q1=B)
        await _teamResponseFiller.Fill(_customizeCardContext);
        await _gamepadConfigFiller.Fill(_customizeCardContext);
        await _trainingProfileFiller.Fill(_customizeCardContext);
    }
    
    protected override void OnParametersSet()
    {
        _loading = false;
    }

    protected override void OnAfterRender(bool firstRender)
    {
        if (!_openTeamsTab || _teamsTabOpened || _loading || _tabs is null || _errorMessage is not null) return;
        _teamsTabOpened = true;
        _tabs.ActivatePanel(TeamsPanelId);
    }
    
    private async Task SaveAll()
    {
        _buttonStatusContext.SaveAllButtonDisabled = true;
        _progressContext.HideSaveAllProgress = "visible";
        StateHasChanged();

        await _basicProfileSaver.Save(_customizeCardContext, _progressContext, Snackbar, StateHasChanged);
        
        await _naviProfileSaver.Save(_customizeCardContext, _progressContext, Snackbar, StateHasChanged);
        await _naviCostumeSaver.Save(_customizeCardContext, _progressContext, Snackbar, StateHasChanged);
        await _favouriteMobileSuitSaver.Save(_customizeCardContext, _progressContext, Snackbar, StateHasChanged);
        await _msCostumeSaver.Save(_customizeCardContext, _progressContext, Snackbar, StateHasChanged);
        await _msSkinSaver.Save(_customizeCardContext, _progressContext, Snackbar, StateHasChanged);
        await _customMessageGroupSaver.Save(_customizeCardContext, _progressContext, Snackbar, StateHasChanged);
        await _defaultStickerSettingSaver.Save(_customizeCardContext, _progressContext, Snackbar, StateHasChanged);
        await _mobileSuitStickerSettingsSaver.Save(_customizeCardContext, _progressContext, Snackbar, StateHasChanged);
        // await _cpuTriadPartnerSaver.Save(_customizeCardContext, _progressContext, Snackbar, StateHasChanged); // Triad CPU Partner disabled (Q1=B)
        await _teamSaver.Save(_customizeCardContext, _progressContext, Snackbar, StateHasChanged);
        await _gamepadConfigSaver.Save(_customizeCardContext, _progressContext, Snackbar, StateHasChanged);
        await _TrainingProfileSaver.Save(_customizeCardContext, _progressContext, Snackbar, StateHasChanged);
        
        _progressContext.HideSaveAllProgress = "invisible";
        _buttonStatusContext.SaveAllButtonDisabled = false;
        StateHasChanged();
    }
}