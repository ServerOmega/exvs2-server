using WebUIInfinite.Client.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using WebUIInfinite.Client.Command.ViewCard.Filler;
using WebUIInfinite.Client.Context.ViewCard;

namespace WebUIInfinite.Client.Pages;

public partial class ViewCard
{
    [Inject] private HttpClient CardLoginHttp { get; set; } = null!;   // fix2: saved-login check

    [Parameter]
    public string ChipId { get; set; } = string.Empty;
    
    [Parameter]
    public string AccessCode { get; set; } = string.Empty;

    [Inject]
    private IJSRuntime? _jsRuntime { get; set; }
    
    private string? errorMessage = null;
    
    private readonly List<BreadcrumbItem> breadcrumbs = new();
    
    private readonly ViewCardContext _viewCardContext = new();
    
    [Inject] private TriadCourseOverallResultFiller _triadCourseOverallResultFiller { get; set; }
    [Inject] private BattleHistoriesFiller _battleHistoriesFiller { get; set; }
    [Inject] private CardStatsFiller _cardStatsFiller { get; set; }
    
    private bool _loading = true;
    
    protected override async Task OnInitializedAsync()
    {
        await base.OnInitializedAsync();
        breadcrumbs.Add(new BreadcrumbItem("Menu", href: $"Cards/SingularCardMenu/{ChipId}", disabled: false));

        AccessCode = await _jsRuntime.InvokeAsync<string>("accessCode.get", ChipId);
        // fix2 2026-11-15: never send an access code with a chip id it does not belong to (500 "Card Profile is invalid")
        if (!string.IsNullOrEmpty(AccessCode) && !await CardLogin.Verify(CardLoginHttp, ChipId, AccessCode))
        {
            await _jsRuntime.InvokeVoidAsync("accessCode.clear");
            AccessCode = string.Empty;
        }
        
        if (string.IsNullOrEmpty(AccessCode))
        {
            Snackbar.Add($"Invalid access code!", Severity.Error);
            return;
        }
        
        _viewCardContext.AccessCode = AccessCode;
        _viewCardContext.ChipId = ChipId;

        await _triadCourseOverallResultFiller.Fill(_viewCardContext);
        await _battleHistoriesFiller.Fill(_viewCardContext);
        await _cardStatsFiller.Fill(_viewCardContext);
    }
    
    protected override void OnParametersSet()
    {
        _loading = false;
    }

}