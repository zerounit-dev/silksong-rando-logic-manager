using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.JSInterop;

namespace SilksongRandoLogicManager.Client;

public partial class App
{
    public readonly record struct RoomActionState(bool Unfinished, bool Failed, bool Active);
    private Func<RoomActionState>? roomActionState;
    private enum DepartureMode { Framework, Document, Recovery, Logout, CacheReload }
    private sealed record DepartureIdentity(Guid Id, object Visit, string Target, string? HistoryState, DepartureMode Mode, Func<bool>? TargetValid, bool OneClick);
    private sealed record DirectRoomDestination(object Visit, string Target, Func<bool> Valid, bool Unattended);
    private DirectRoomDestination? directRoomDestination;
    public void NavigateRoomAction(object visit, string target, Func<bool> valid, bool unattended = false)
    {
        if (!CanInteract || !ReferenceEquals(visit, roomWorkspaceOwner) || !valid()) return;
        var intent = new DirectRoomDestination(visit, Navigation.ToAbsoluteUri(target).AbsoluteUri, valid, unattended);
        // WASM NavigateTo starts the managed location-changing handler synchronously.
        // Only that invocation may take this origin, before any handler await.
        directRoomDestination = intent;
        try { Navigation.NavigateTo(intent.Target); }
        finally { if (ReferenceEquals(directRoomDestination, intent)) directRoomDestination = null; }
    }
    private sealed class Departure(DepartureIdentity identity, CancellationToken cancellation)
    {
        public DepartureIdentity Identity { get; } = identity;
        public CancellationToken Cancellation { get; } = cancellation;
        public TaskCompletionSource<bool> Signal { get; set; } = NewSignal();
        public bool Confirmed { get; set; }
        public bool LeaveNow { get; set; }
        public bool Retired { get; set; }
        public static TaskCompletionSource<bool> NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private Departure? roomDeparture, replacementDeparture;
    private Departure? InlineRoomNavigation => replacementDeparture is null && roomDeparture is { Identity.OneClick: true } request
        && DepartureOwns(request) ? request : null;
    private bool NeedsDepartureDialog => roomDeparture is { } request
        && (replacementDeparture is not null || !request.Identity.OneClick && !request.Confirmed);
    private string? CurrentDepartureChoice => NeedsDepartureDialog && roomDeparture is { } request
        ? DepartureChoiceOwner(request, replacementDeparture) : null;
    private static string DepartureChoiceOwner(Departure request, Departure? replacement)
        => $"{request.Identity.Id:N}/{replacement?.Identity.Id:N}";
    private ElementReference departureDialog;
    private bool departureDialogPending;
    private string? departureFeedback;
    private Guid? recoveryWarningSuppression;
    private RoomActionState lastRoomActionState;
    // Retires only post-create navigation, including non-Room away/back and
    // workspace replacement without a different final URL.
    private object creationNavigationOwner = new();
    public void PublishRoomQueueWarning(object visit)
    { if (ReferenceEquals(visit, roomWorkspaceOwner)) PublishRoomWarning(); }

    private void PublishRoomWarning()
    {
        if (module is IJSInProcessObjectReference native)
            native.InvokeVoid("setRoomQueueWarning", !disposed && !Runtime.Discarding && roomWorkspaceOwner is not null
                && recoveryWarningSuppression is null && roomActionState?.Invoke().Unfinished == true);
    }
    public void ObserveRoomActions(object visit)
    {
        if (!ReferenceEquals(visit, roomWorkspaceOwner)) return;
        PublishRoomWarning();
        var state = roomActionState?.Invoke() ?? default;
        var changed = state != lastRoomActionState;
        lastRoomActionState = state;
        if (!state.Active && roomDeparture is not null) { CancelRoomDeparture(); return; }
        if (state.Failed)
        {
            const string feedback = "The requested action was canceled. Recover room changes, then invoke the action again.";
            if (roomDeparture is { Identity.Mode: not DepartureMode.Recovery })
            {
                CancelRoomDeparture(feedback);
                return;
            }
            if (replacementDeparture is { Identity.OneClick: true } navigation)
            {
                // A recovery Refresh can outlive a queue failure, but a competing
                // ordinary navigation must not survive it as a replacement choice.
                RetireDepartureAndPromote(navigation);
                departureFeedback = feedback;
                if (!disposed) StateHasChanged();
            }
        }
        roomDeparture?.Signal.TrySetResult(true);
        if (changed && roomDeparture is not null && !disposed) StateHasChanged();
    }
    private void RetireDeparture(Departure request)
    {
        request.Retired = true; request.Signal.TrySetResult(false);
        if (ReferenceEquals(roomDeparture, request)) roomDeparture = null;
        if (ReferenceEquals(replacementDeparture, request)) replacementDeparture = null;
    }
    private void RetireDepartureAndPromote(Departure request)
    {
        var wasCurrent = ReferenceEquals(roomDeparture, request);
        var wasReplacement = ReferenceEquals(replacementDeparture, request);
        var outgoing = wasCurrent || wasReplacement ? CurrentDepartureChoice : null;
        RetireDeparture(request);
        if (wasCurrent && replacementDeparture is { } successor)
        {
            replacementDeparture = null;
            if (DepartureOwns(successor)) roomDeparture = successor;
            else RetireDeparture(successor);
        }
        if (wasCurrent || wasReplacement) ResumeDepartureAfterChoice(outgoing);
    }
    private void ResumeDepartureAfterChoice(string? outgoing)
    {
        if (NeedsDepartureDialog)
        {
            TryCloseDepartureDialog(outgoing);
            departureDialogPending = true;
        }
        else CloseDepartureDialog(outgoing);
        roomDeparture?.Signal.TrySetResult(true);
    }
    public void FailRoomActionObservation(object visit)
    {
        if (!ReferenceEquals(roomWorkspaceOwner, visit)) return;
        // Managed retirement must still succeed if the browser warning/dialog
        // interop itself failed. The retired dialog is removed on render, and
        // native Escape can dismiss its old node until then.
        var outgoing = CurrentDepartureChoice;
        if (roomDeparture is { } request) RetireDeparture(request);
        if (replacementDeparture is { } replacement) RetireDeparture(replacement);
        TryCloseDepartureDialog(outgoing);
        departureFeedback = "The requested action was canceled because room completion could not be observed.";
        if (!disposed) StateHasChanged();
    }
    private void CancelRoomDeparture(string? feedback = null)
    {
        var outgoing = CurrentDepartureChoice;
        if (roomDeparture is { } request) RetireDeparture(request);
        if (replacementDeparture is { } replacement) RetireDeparture(replacement);
        departureFeedback = feedback;
        CloseDepartureDialog(outgoing);
        if (!disposed) StateHasChanged();
    }
    private void CloseDepartureDialog(string? outgoing)
    {
        departureDialogPending = false;
        // Close the outgoing node while connected so its native focus return
        // runs before rendering (and later showing) a differently keyed choice.
        if (outgoing is not null && module is IJSInProcessObjectReference native)
            native.InvokeVoid("closeRoomDepartureDialog", departureDialog, outgoing);
    }
    private void TryCloseDepartureDialog(string? outgoing)
    {
        try { CloseDepartureDialog(outgoing); }
        catch (Exception exception) { Console.Error.WriteLine(exception); }
    }
    private bool DepartureOwns(Departure request) => CanInteract && !request.Retired
        && ReferenceEquals(roomWorkspaceOwner, request.Identity.Visit) && !request.Cancellation.IsCancellationRequested;
    private bool ValidDepartureTarget(Departure request, bool deferred = false)
    {
        if (!DepartureOwns(request) || roomActionState?.Invoke().Active != true || errorOpen || roomSwitch is not null || roomLoadOwner is not null
            || request.Identity.TargetValid?.Invoke() == false) return false;
        var uri = Navigation.ToAbsoluteUri(request.Identity.Target);
        if (uri.Scheme is not ("http" or "https")) return false;
        if (Locked) return false;
        if (request.Identity.Mode == DepartureMode.Recovery) return roomActionState?.Invoke() is { Failed: true } or { Unfinished: false };
        if (uri.AbsoluteUri.StartsWith(Navigation.BaseUri, StringComparison.Ordinal))
        {
            var path = Navigation.ToBaseRelativePath(uri.AbsoluteUri);
            var room = RoomRoute(path) ?? (deferred && request.Identity.OneClick ? AuditRoom(path) : null);
            if (room is { } id && !Catalogue.Rooms.ContainsKey(id)) return false;
        }
        return true;
    }
    private async Task<bool> AdmitRoomDepartureAsync(string target, string? history, DepartureMode mode, CancellationToken cancellation, Func<bool>? valid = null, Guid? dispatch = null, bool oneClick = false)
    {
        if (!CanInteract) return false;
        if (roomWorkspaceOwner is not { } visit) return true;
        if (valid?.Invoke() == false) return false;
        if (mode == DepartureMode.Framework && Navigation.ToAbsoluteUri(target).AbsoluteUri.StartsWith(Navigation.BaseUri, StringComparison.Ordinal)
            && RoomRoute(Navigation.ToBaseRelativePath(Navigation.ToAbsoluteUri(target).AbsoluteUri)) is { } sameRoom
            && sameRoom == RoomRoute(Navigation.ToBaseRelativePath(Navigation.Uri))) return !Locked && !errorOpen;
        var state = roomActionState?.Invoke() ?? default;
        if (mode != DepartureMode.Recovery && state.Failed)
        {
            departureFeedback = "This action cannot complete until room changes are recovered. Invoke it again after recovery.";
            StateHasChanged(); return false;
        }
        var identity = new DepartureIdentity(dispatch ?? Guid.NewGuid(), visit, Navigation.ToAbsoluteUri(target).AbsoluteUri, history, mode, valid, oneClick);
        var request = new Departure(identity, cancellation);
        if (roomDeparture is { } obsolete && !DepartureOwns(obsolete))
        {
            var outgoing = CurrentDepartureChoice;
            RetireDeparture(obsolete);
            if (replacementDeparture is { } staleChoice) RetireDeparture(staleChoice);
            CloseDepartureDialog(outgoing);
        }
        if (!state.Unfinished && roomDeparture is null)
        {
            if (!ValidDepartureTarget(request)) return false;
            return await DispatchDocumentAsync(request);
        }
        if (roomDeparture is { } existing)
        {
            if (mode != DepartureMode.Framework && existing.Identity.Target == identity.Target && existing.Identity.Mode == mode)
            { departureDialogPending = !existing.Confirmed; StateHasChanged(); return false; }
            var outgoing = CurrentDepartureChoice;
            if (replacementDeparture is { } oldReplacement) RetireDeparture(oldReplacement);
            replacementDeparture = request;
            TryCloseDepartureDialog(outgoing);
        }
        else
        {
            roomDeparture = request;
            if (oneClick) request.Signal.TrySetResult(true);
        }
        departureFeedback = null;
        departureDialogPending = NeedsDepartureDialog;
        StateHasChanged();
        try
        {
        using var registration = cancellation.Register(() =>
        {
            request.Signal.TrySetResult(false);
            _ = InvokeAsync(() =>
            {
                if (ReferenceEquals(roomDeparture, request) || ReferenceEquals(replacementDeparture, request))
                {
                    RetireDepartureAndPromote(request);
                    departureFeedback = "Navigation was canceled or superseded."; StateHasChanged();
                }
            });
        });
        // State-transition notification, not polling or a second queue drain. A
        // new accepted suffix or replacement choice can revoke a completed signal.
        while (await request.Signal.Task)
        {
            request.Signal = Departure.NewSignal();
            if (!DepartureOwns(request)) break;
            if (!ReferenceEquals(roomDeparture, request) || replacementDeparture is not null
                || !oneClick && !request.Confirmed) continue;
            state = roomActionState?.Invoke() ?? default;
            if (mode != DepartureMode.Recovery && state.Failed) break;
            if (mode != DepartureMode.Recovery && state.Unfinished && !request.LeaveNow) continue;
            if (!ValidDepartureTarget(request, deferred: true)) break;
            // No await from fresh certification/consumption to dispatch/return.
            RetireDeparture(request);
            StateHasChanged();
            if (mode == DepartureMode.Recovery) { recoveryWarningSuppression = identity.Id; PublishRoomWarning(); }
            return await DispatchDocumentAsync(request);
        }
        if (ReferenceEquals(roomDeparture, request) || ReferenceEquals(replacementDeparture, request))
        { RetireDepartureAndPromote(request); departureFeedback = "The requested action was canceled; its target or room state changed."; StateHasChanged(); }
        return false;
        }
        finally
        {
            if (!request.Retired && (ReferenceEquals(roomDeparture, request) || ReferenceEquals(replacementDeparture, request)))
                RetireDepartureAndPromote(request);
        }
    }
    private void ConfirmRoomDeparture(Guid id)
    {
        if (roomDeparture is not { Identity.OneClick: false } request || request.Identity.Id != id
            || replacementDeparture is not null || !DepartureOwns(request)) return;
        var outgoing = CurrentDepartureChoice;
        request.Confirmed = true; CloseDepartureDialog(outgoing); request.Signal.TrySetResult(true); StateHasChanged();
    }
    private void LeaveRoomNow(Guid id)
    {
        if (InlineRoomNavigation is not { } request || request.Identity.Id != id) return;
        // Consent skips only the unfinished-work test for this request. The
        // original invocation still certifies live ownership, health and target.
        if (roomActionState?.Invoke() is { Active: true, Failed: false, Unfinished: true })
            request.LeaveNow = true;
        request.Signal.TrySetResult(true);
    }
    private void CancelRoomNavigation(Guid id)
    {
        if (InlineRoomNavigation?.Identity.Id == id) CancelRoomDeparture();
    }
    private void ChooseDepartureReplacement(Guid original, Guid incoming, bool replace)
    {
        if (roomDeparture is not { } current || replacementDeparture is not { } next
            || current.Identity.Id != original || next.Identity.Id != incoming) return;
        if (!DepartureOwns(next))
            RetireDepartureAndPromote(next);
        else if (!DepartureOwns(current))
            RetireDepartureAndPromote(current);
        else if (replace)
        {
            next.Confirmed = roomActionState?.Invoke().Unfinished != true;
            RetireDepartureAndPromote(current);
        }
        else
            RetireDepartureAndPromote(next);
        StateHasChanged();
    }
    private void CancelRoomDeparture(Guid id)
    {
        if (roomDeparture?.Identity.Id != id && replacementDeparture?.Identity.Id != id) return;
        CancelRoomDeparture();
    }
    private void CancelDepartureChoice(Guid? current, Guid? replacement)
    {
        if (current is not null && NeedsDepartureDialog && roomDeparture?.Identity.Id == current
            && replacementDeparture?.Identity.Id == replacement)
            CancelRoomDeparture();
    }
    private DirectRoomDestination? TakeDirectRoomDestination(LocationChangingContext context)
    {
        var direct = directRoomDestination;
        if (direct is null || context.IsNavigationIntercepted || !ReferenceEquals(direct.Visit, roomWorkspaceOwner)
            || direct.Target != Navigation.ToAbsoluteUri(context.TargetLocation).AbsoluteUri) return null;
        directRoomDestination = null;
        return direct;
    }
    private async Task<bool> AdmitFrameworkRoomDepartureAsync(LocationChangingContext context,
        DirectRoomDestination? direct, string absoluteTarget, bool sceneCompletionNavigation)
    {
        var invocation = Guid.NewGuid();
        var visit = roomWorkspaceOwner;
        try
        {
            var oneClick = direct?.Unattended != true && !sceneCompletionNavigation
                && absoluteTarget.StartsWith(Navigation.BaseUri, StringComparison.Ordinal);
            if ((direct is null || ReferenceEquals(direct.Visit, visit))
                && await AdmitRoomDepartureAsync(absoluteTarget, context.HistoryEntryState, DepartureMode.Framework,
                    context.CancellationToken, direct?.Valid, invocation, oneClick))
                return true;
            context.PreventNavigation();
        }
        catch (Exception exception)
        {
            context.PreventNavigation();
            if (ReferenceEquals(roomWorkspaceOwner, visit) && (roomDeparture is null || roomDeparture.Identity.Id == invocation))
            { departureFeedback = "Navigation could not be admitted. Room work has been retained."; StateHasChanged(); }
            Console.Error.WriteLine(exception);
        }
        return false;
    }
    public bool HasRequestedRoomAction(object visit) => ReferenceEquals(roomWorkspaceOwner, visit) && roomDeparture is not null;
    public Task RefreshRoomDocumentAsync(object visit)
        => ReferenceEquals(visit, roomWorkspaceOwner) ? DepartDocumentAsync(Navigation.Uri, true) : Task.CompletedTask;
    private async Task DepartDocumentAsync(string target, bool recovery)
    {
        if (!CanInteract) return;
        var visit = roomWorkspaceOwner;
        var dispatch = Guid.NewGuid();
        if (recovery) CancelRoomDeparture();
        try
        {
            if (visit is null)
            {
                if (CanInteract && !Locked && !errorOpen)
                    ((IJSInProcessObjectReference)module!).InvokeVoid("dispatchRoomDocument", Navigation.ToAbsoluteUri(target).AbsoluteUri, !recovery);
                return;
            }
            await AdmitRoomDepartureAsync(target, null, recovery ? DepartureMode.Recovery : DepartureMode.Document, lifetime.Token, dispatch: dispatch);
        }
        catch (Exception exception)
        {
            if (ReferenceEquals(visit, roomWorkspaceOwner) && recoveryWarningSuppression == dispatch)
            { recoveryWarningSuppression = null; PublishRoomWarning(); }
            if (ReferenceEquals(visit, roomWorkspaceOwner) && roomDeparture is null)
                await ReportRoomErrorAsync(exception, "Refresh or navigation could not be dispatched. Local work is retained; no write was repeated.");
            else Console.Error.WriteLine(exception);
        }
    }
    private Task<bool> DispatchDocumentAsync(Departure request)
    {
        if (!CanInteract) return Task.FromResult(false);
        if (request.Identity.Mode == DepartureMode.Framework) return Task.FromResult(true);
        if (request.Identity.Mode == DepartureMode.CacheReload)
            return ExecuteCacheReplacementAsync();
        if (request.Identity.Mode == DepartureMode.Logout)
            return ExecuteLogoutAsync();
        ((IJSInProcessObjectReference)module!).InvokeVoid("dispatchRoomDocument", request.Identity.Target, request.Identity.Mode == DepartureMode.Document);
        return Task.FromResult(true);
    }
}
