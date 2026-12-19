using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Silksong_Rando_Logic_Manager.Services;
using SilksongRandoLogicManager.Contracts;
using SilksongRandoLogicManager.Contracts.Diagnostics;

namespace SilksongRandoLogicManager.Client;

public sealed partial class ConfirmedCatalogue
{
    private sealed class OverlayRequest(MapGeometryVersion version, CancellationToken lifetime) : IDisposable
    {
        internal MapGeometryVersion Version { get; } = version;
        internal CancellationTokenSource Cancellation { get; } = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        public void Dispose() => Cancellation.Dispose();
    }

    private MapDataOwner.Display? displayedMap;
    private sealed record OverlayFailure(MapGeometryVersion Version);
    private OverlayFailure? overlayFailure;
    private OverlayRequest? overlayRequest;
    private readonly Dictionary<object, Func<bool>> mapOverlayHosts = [];
    private bool retainedOverlay;
    private bool CanOfferMapOverlay => retainedOverlay || mapOverlayHosts.Values.Any(visible => visible());
    internal event Action? MapOverlayChanged;
    private OverlayFailure? CurrentOverlayFailure => overlayFailure is { } failed && acceptedMap?.Version == failed.Version ? failed : null;
    internal object? ConfirmedSurfaceWitness => (object?)displayedMap ?? (object?)CurrentOverlayFailure ?? acceptedMap;
    // Not-started is pending too: the first mounted render precedes its
    // demand callback, but already knows that the accepted map is installed.
    private bool MapOverlayPreparing => acceptedMap is { Version: not null, Entry.Map.ImageSha256: not null } &&
        CurrentOverlayFailure is null;
    internal bool MapOverlayUnavailable => acceptedMap is { Entry.Map.ImageSha256: not null } map &&
        (map.Version is null || CurrentOverlayFailure is not null);

    // Called by the actual visible Home/Room consumer, never by Project/Render,
    // Links-only acquisition, generic Refresh, or ordinary app startup.
    internal void SetMapOverlayHost(object host, Func<bool> visible, object? rendered = null, bool retry = false)
    {
        if (disposed || RuntimeRetired) return;
        if (!visible()) { RemoveMapOverlayHost(host); return; }
        var newDemand = mapOverlayHosts.TryAdd(host, visible);
        if (displayedMap is not null && ReferenceEquals(displayedMap, rendered)) retainedOverlay = true;
        if (newDemand || retry) ReconcileMapOverlay(demand: true);
    }

    internal void RemoveMapOverlayHost(object host)
    {
        if (mapOverlayHosts.Remove(host) && !CanOfferMapOverlay) ReleaseUnrenderedOverlay();
    }

    private void ReleaseUnrenderedOverlay()
    {
        // A result bound immediately before departure is not last-good until
        // a live host has actually rendered its witness.
        RetireMapOverlay();
        displayedMap = null;
        displayedStatuses = null;
    }

    private void RetireMapOverlay()
    {
        var retired = overlayRequest;
        overlayRequest = null;
        retired?.Cancellation.Cancel();
    }

    // The local entry has already settled. Pending/failed work cannot replace
    // the display or hold the local operation, and cannot solicit a local read.
    private void ReconcileMapOverlay(bool demand = false)
    {
        if (disposed || RuntimeRetired) return;
        var map = acceptedMap;
        var version = map is { Entry.Map.ImageSha256: not null } ? map.Version : null;
        if (overlayRequest is { } old && old.Version != version) RetireMapOverlay();
        if (overlayFailure?.Version != version) overlayFailure = null;
        if (map?.Entry.Map?.ImageSha256 is null)
        {
            displayedMap = null; // Authoritative no-map/unusable image identity.
            displayedStatuses = null;
            retainedOverlay = false;
            return;
        }
        if (!CanOfferMapOverlay) { ReleaseUnrenderedOverlay(); return; }
        if (version is null) return;
        if (displayedMap is { } displayed && displayed.Version == version)
        {
            // Frame/context and decoration can change without changing paths.
            // Rebind only the accepted facts; no HTTP or polygon work on a hit.
            if (!ReferenceEquals(displayed.Entry, map.Entry) || !ReferenceEquals(displayedStatuses, map.Statuses))
            {
                try
                {
                    displayedMap = MapDataOwner.BindOverlay(map.Entry, version, displayed.Geometry, map.Statuses, displayed);
                    displayedStatuses = map.Statuses;
                    overlayFailure = null;
                }
                catch (JsonException error) { overlayFailure = new(version); Console.Error.WriteLine(error); }
            }
            return;
        }
        if (overlayRequest is not null || !demand && CurrentOverlayFailure is not null) return;
        var restarting = CurrentOverlayFailure is not null;
        overlayFailure = null;
        var request = overlayRequest = new(version, lifetime.Token);
        if (restarting) NotifyMapOverlay();
        _ = FetchMapOverlayAsync(request);
    }

    private IReadOnlyDictionary<Guid, RoomStatus>? displayedStatuses;

    private void NotifyMapOverlay()
    {
        try { MapOverlayChanged?.Invoke(); }
        catch (Exception error) { Console.Error.WriteLine(error); }
    }

    private async Task FetchMapOverlayAsync(OverlayRequest request)
    {
        bool Owned() => !disposed && !RuntimeRetired && ReferenceEquals(overlayRequest, request)
            && acceptedMap?.Version == request.Version && acceptedMap.Entry.Map?.ImageSha256 is not null
            && CanOfferMapOverlay;
        void RuntimeChanged() { if (RuntimeRetired && ReferenceEquals(overlayRequest, request)) RetireMapOverlay(); }
        runtime.Changed += RuntimeChanged;
        bool notify = false;
        try
        {
            if (!Owned()) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(request.Cancellation.Token);
            timeout.CancelAfter(http.Timeout);
            var token = timeout.Token;
            var version = request.Version;
            var url = $"/api/v3/map-geometry?run={version.RunId:D}&started={version.StartedUtc.Ticks.ToString(CultureInfo.InvariantCulture)}";
            // The WASM HttpClient uses native same-origin Fetch's default cache
            // mode. No manually supplied validator or stored response body.
            using var timing = OperationTiming.Start("map.overlay.request");
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            if (!Owned()) return;
            if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.ServiceUnavailable)
            {
                var error = await response.Content.ReadFromJsonAsync<ApiError>(Json, token);
                if (!Owned()) return;
                if (response.StatusCode == HttpStatusCode.Conflict && error?.Code == "map_geometry_version_mismatch" ||
                    response.StatusCode == HttpStatusCode.ServiceUnavailable && error?.Code == "map_geometry_unavailable")
                {
                    overlayFailure = new(version);
                    notify = true;
                    return;
                }
            }
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType != "application/json")
                throw new JsonException("Expected the prepared map JSON representation.");
            var bytes = await response.Content.ReadAsByteArrayAsync(token);
            timing.End(TimingOutcome.Returned);
            if (!Owned()) return;
            using var decode = OperationTiming.Start("map.overlay.decode");
            var payload = JsonSerializer.Deserialize<PreparedMapGeometry>(bytes, Json);
            if (payload is null || payload.Version != version || payload.Version.StartedUtc.Kind != DateTimeKind.Utc || payload.Geometry is null)
                throw new JsonException("The prepared map response did not match the accepted version.");
            decode.End(TimingOutcome.Returned);

            using var validation = OperationTiming.Start("map.overlay.validate-bind");
            // No await between validating against the latest accepted entry and
            // swapping its complete paths, hit targets and context.
            if (!Owned() || acceptedMap is not { } map) return;
            var candidate = MapDataOwner.BindOverlay(map.Entry, version, payload.Geometry, map.Statuses);
            displayedMap = candidate;
            displayedStatuses = map.Statuses;
            overlayFailure = null;
            validation.End();
            notify = true;
        }
        catch (Exception error) when (Owned())
        {
            overlayFailure = new(request.Version);
            notify = true;
            if (error is SessionAccessException) BackgroundFailed?.Invoke(error);
            else Console.Error.WriteLine(error);
        }
        catch when (!Owned()) { }
        finally
        {
            runtime.Changed -= RuntimeChanged;
            var publish = notify && Owned();
            if (ReferenceEquals(overlayRequest, request)) overlayRequest = null;
            request.Dispose();
            if (publish) NotifyMapOverlay();
        }
    }
}
