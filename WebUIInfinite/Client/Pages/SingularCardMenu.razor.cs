using System.Net.Http.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;
using Throw;
using WebUIInfinite.Shared.Dto.Response;

namespace WebUIInfinite.Client.Pages;

public partial class SingularCardMenu
{
    [Parameter]
    public string ChipId { get; set; } = string.Empty;
    
    [Parameter]
    public string AccessCode { get; set; } = string.Empty;
    
    [Inject]
    private IJSRuntime? _jsRuntime { get; set; }
    
    private BareboneCardProfile _cardProfile = new BareboneCardProfile()
    {
        CardId = 0,
        ChipId = "",
        UserName = ""
    };
    
    private string? errorMessage = null;
    
    protected override async Task OnInitializedAsync()
    {
        await base.OnInitializedAsync();
        errorMessage = null;

        AccessCode = await _jsRuntime.InvokeAsync<string>("accessCode.get", ChipId);
        
        if (string.IsNullOrEmpty(AccessCode))
        {
            Snackbar.Add(localizer["invalid_user_login"], Severity.Error);
            errorMessage = localizer["invalid_user_login"];
            return;
        }
        
        var cardProfileResponse = await Http.GetFromJsonAsync<BareboneCardProfile>($"ui/card/getBy/{AccessCode}");
        cardProfileResponse.ThrowIfNull();

        _cardProfile = cardProfileResponse;

        if (_cardProfile.CardId == 0 || _cardProfile.ChipId != ChipId)
        {
            await _jsRuntime.InvokeVoidAsync("accessCode.clear");   // saved code belongs to another card
            Snackbar.Add(localizer["invalid_user_login"], Severity.Error);
            errorMessage = localizer["invalid_user_login"];
        }
    }
    
    private void OnEditCardClicked()
    {
        NavManager.NavigateTo($"Cards/Customize/{ChipId}"); 
    }
    
    private void OnFriendsClicked()
    {
        NavManager.NavigateTo($"Cards/Friends/{ChipId}");
    }

    private void OnRoomsClicked()
    {
        NavManager.NavigateTo($"Cards/Rooms/{ChipId}");
    }

    private void OnLmsClicked()
    {
        NavManager.NavigateTo($"Cards/Lms/{ChipId}");
    }

    private void OnTeamsClicked()
    {
        NavManager.NavigateTo(WebUIInfinite.Shared.Models.TagTeamLinks.ListHref(ChipId));
    }

    private void OnViewCardClicked()
    {
        NavManager.NavigateTo($"Cards/ViewDetail/{ChipId}"); 
    }
}