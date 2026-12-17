using Microsoft.AspNetCore.Components;
using Silksong_Rando_Logic_Manager.Services;
using SilksongRandoLogicManager.Client.Components;
using SilksongRandoLogicManager.Contracts;

namespace SilksongRandoLogicManager.Client.Pages;

public partial class Home
{
    [CascadingParameter] public App Shell { get; set; } = default!;
    [SupplyParameterFromQuery(Name = "editMapLinksForRoom")] public Guid? EditMapLinksForRoom { get; set; }
    private readonly CancellationTokenSource lifetime = new();
    private LandingAreaMapView? landing;
    private MapLinksDialog? mapLinks;
    private bool linksOpen;
    private Guid? openedQuery;
    private bool disposed, loading, openingLinks;
    private long generation, artworkRefresh;
    private string? observedMapState;
    private bool Current => !disposed && Shell.CanInteract && App.IsHomeRoute(Navigation.ToBaseRelativePath(Navigation.Uri));
    private bool ToolsBlocked => loading || openingLinks || !Shell.CanUseLanding(this) || linksOpen;

    protected override async Task OnInitializedAsync()
    {
        Catalogue.Changed += LocalMapChanged;
        landing = Shell.TakeInitialLanding();
        if (landing is null) await RefreshMapAsync(false);
    }

    private void LocalMapChanged()
    {
        if (!Current || Catalogue.ConfirmedMapStateId is not { } state || state == observedMapState) return;
        _ = AdoptLocalMapAsync(generation);
    }
    private async Task AdoptLocalMapAsync(long operation)
    {
        bool Owns() => Current && operation == generation;
        var targetState = Catalogue.ConfirmedMapStateId;
        try
        {
            var value = await Catalogue.LoadLandingAsync(Owns, lifetime.Token);
            if (Owns() && value is not null)
            { landing = value; observedMapState = targetState; StateHasChanged(); }
        }
        catch (OperationCanceledException) when (!Owns()) { }
        catch (Exception error) { if (Owns()) await Shell.ReportLandingErrorAsync(error, "The map could not be refreshed. The current map, if available, has been retained."); }
    }

    private async Task OpenQueryLinksAsync()
    {
        if (EditMapLinksForRoom is { } id && openedQuery != id && Current && !ToolsBlocked && mapLinks is not null)
        {
            openedQuery = id;
            await OpenLinksAsync(new(id, null));
            if (Current) StateHasChanged();
        }
    }
    private async Task RefreshMapAsync(bool explicitRefresh = true)
    {
        if (!Current || loading || linksOpen || !Shell.LockLanding(this)) return;
        using var timing = OperationTiming.Start("map.home.combined-read-decode-preparation");
        var operation = ++generation; loading = true;
        try
        {
            var value = explicitRefresh
                ? await Catalogue.RefreshLandingMapAsync(() => Current && operation == generation, lifetime.Token)
                : await Catalogue.LoadLandingAsync(() => Current && operation == generation, lifetime.Token);
            if (Current && operation == generation && value is not null)
            {
                landing = value;
                if (explicitRefresh) artworkRefresh++;
                timing.End();
            }
        }
        catch (Exception exception) { if (Current && operation == generation) await Shell.ReportLandingErrorAsync(exception, "The map could not be refreshed. The current map, if available, has been retained."); }
        finally { if (operation == generation) loading = false; await Shell.ReleaseLandingAsync(this); }
    }
    private void NavigateRoom(AreaMapSurface.LinkedMapRoomIntent intent)
    { if (Current && !ToolsBlocked && !Shell.NavigationBlocked && !Shell.GeneralErrorOpen) Navigation.NavigateTo($"/rooms/{intent.TargetRoomId}"); }
    private async Task OpenLinksAsync(AreaMapSurface.MapLinkContextIntent intent)
    {
        if (!Current || ToolsBlocked || mapLinks is null || !Shell.LockLanding(this)) return;
        using var timing = OperationTiming.Start("map.home.open-links");
        openingLinks = true;
        StateHasChanged();
        try
        {
            await Shell.RememberLandingInitiatorAsync();
            if (Current) linksOpen = await mapLinks.OpenAsync(intent);
            timing.End(!Current ? TimingOutcome.Retired : linksOpen ? TimingOutcome.Complete : TimingOutcome.FailedOrRetired);
        }
        catch (Exception exception) { if (Current) await Shell.ReportLandingErrorAsync(exception, "Map links could not be loaded."); }
        finally { openingLinks = false; if (!linksOpen) await Shell.ReleaseLandingAsync(this); if (Current) StateHasChanged(); }
    }
    private async Task LinksClosedAsync(bool changed)
    {
        linksOpen = false;
        await Shell.ReleaseLandingAsync(this);
    }
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!Current || !Shell.CanInteract) return;
        try { await OpenQueryLinksAsync(); }
        catch (Exception exception) { if (Current && !Shell.GeneralErrorOpen) await Shell.ReportLandingErrorAsync(exception, "The map dialog could not be displayed."); }
    }
    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true; Catalogue.Changed -= LocalMapChanged; generation++; lifetime.Cancel();
        try { await Shell.ReleaseLandingAsync(this); }
        finally { lifetime.Dispose(); }
    }
}
