using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Silksong_Rando_Logic_Manager.Data;
using System.Buffers;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using Silksong_Rando_Logic_Manager.Authentication;
using SilksongRandoLogicManager.Contracts;

namespace Silksong_Rando_Logic_Manager.Services;

public enum RequirementBearingRowKind { Transition, Connection, Check }

public sealed record RequirementValidationRowResult(
    RequirementBearingRowKind Kind,
    Guid EntityId,
    Guid RoomId,
    string Requirements,
    bool? Succeeded);

/// <summary>
/// Fresh transient results from one atomic validation preflight. A future graph
/// workflow may consume these results; persisted status alone is not preflight output.
/// </summary>
public sealed record RequirementValidationPreflightResult(
    IReadOnlyList<RequirementValidationRowResult> Rows,
    int Successful,
    int Failed,
    int Unknown)
{
    public SilksongRandoLogicManager.Contracts.SharedMutationSegment? Shared { get; init; }
    public string? HistoryWarning { get; init; }
}

public interface IRequirementValidationService
{
    Task<RequirementValidationPreflightResult> RecheckAllAsync(CancellationToken cancellationToken = default);
    Task<RequirementValidationPreflightResult> RecheckRoomAsync(Guid roomId, CancellationToken cancellationToken = default);
}

public sealed class RequirementValidationOperationException(string message, Exception innerException) : Exception(message, innerException)
{
}

public sealed class RequirementValidationService : IRequirementValidationService
{
    private readonly IDbContextFactory<LogicDbContext> contexts;
    private readonly ILogger<RequirementValidationService> logger;
    private readonly SharedPublicationCoordinator publications;
    private readonly ICommandAdmission admission;

    public RequirementValidationService(IDbContextFactory<LogicDbContext> contexts,
        ILogger<RequirementValidationService> logger, SharedPublicationCoordinator publications, LiveAccess access)
        : this(contexts, logger, publications, new WebCommandAdmission(access)) { }

    private RequirementValidationService(
    IDbContextFactory<LogicDbContext> contexts,
    ILogger<RequirementValidationService> logger, SharedPublicationCoordinator publications, ICommandAdmission admission)
    { this.contexts = contexts; this.logger = logger; this.publications = publications; this.admission = admission; }

    internal static RequirementValidationService CreateForStandaloneBulkImport(IDbContextFactory<LogicDbContext> contexts,
        ILogger<RequirementValidationService> logger, SharedPublicationCoordinator publications) =>
        new(contexts, logger, publications, new StandaloneBulkImportAdmission());
    public Task<RequirementValidationPreflightResult> RecheckAllAsync(CancellationToken cancellationToken = default) =>
        RecheckAllCoreAsync(null, cancellationToken);

    internal Task<RequirementValidationPreflightResult> RecheckAllForClientAsync(SharedCatalogueService catalogue, CancellationToken token) =>
        RecheckAllCoreAsync(catalogue, token);

    private async Task<RequirementValidationPreflightResult> RecheckAllCoreAsync(SharedCatalogueService? catalogue, CancellationToken cancellationToken)
    {
        using var publication = await publications.AcquireAsync(cancellationToken);
        var identity = await admission.AuthorAsync(cancellationToken);
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        await using var transaction = await LogicWriteScope.BeginAsync(db, publication, identity.Actor, cancellationToken);
        try
        {
            var predicates = await LoadPredicatesAsync(db, cancellationToken);
            var items = await LoadItemsAsync(db, cancellationToken);
            var countables = await LoadCountablesAsync(db, cancellationToken);
            var souls = await LoadSoulsAsync(db, cancellationToken);
            var crests = await LoadCrestsAsync(db, cancellationToken);
            var methods = await LoadMethodsAsync(db, cancellationToken);
            var rooms = await db.Rooms.AsNoTracking().Where(row => !row.IsArchived)
                .Select(row => new RequirementValidationRoom(row.Id, row.ReferenceId)).ToListAsync(cancellationToken);
            var activeRoomIds = rooms.Select(row => row.Id).ToArray();
            var checks = await db.CheckLocations.Where(row => !row.IsArchived && activeRoomIds.Contains(row.RoomId)).ToListAsync(cancellationToken);
            var transitions = await db.RoomTransitions.Where(row => !row.IsArchived && activeRoomIds.Contains(row.RoomId)).ToListAsync(cancellationToken);
            var connections = await db.SubroomConnections.Where(row => !row.IsArchived && activeRoomIds.Contains(row.RoomId)).ToListAsync(cancellationToken);
            var explanations = await ExplanationReferenceReader.LoadAsync(db, null, cancellationToken);
            var context = new RequirementValidationContext(predicates, items, rooms,
                checks.Select(row => new RequirementValidationCheck(row.Id, row.RoomId, row.FriendlyName)).ToArray(), countables, souls, crests, methods, explanations);

            var results = new List<RequirementValidationRowResult>(transitions.Count + connections.Count + checks.Count);
            foreach (var row in transitions)
                Apply(row, RequirementBearingRowKind.Transition, ValidateSafely(context, row.RoomId, row.Id, RequirementBearingRowKind.Transition, row.Requirements), results);
            foreach (var row in connections)
                Apply(row, RequirementBearingRowKind.Connection, ValidateSafely(context, row.RoomId, row.Id, RequirementBearingRowKind.Connection, row.Requirements), results);
            foreach (var row in checks)
                Apply(row, RequirementBearingRowKind.Check, ValidateSafely(context, row.RoomId, row.Id, RequirementBearingRowKind.Check, row.Requirements), results);

            using (db.SuppressAuditMetadata()) await db.SaveChangesAsync(cancellationToken);
            await transaction.FinalizeAsync(cancellationToken);
            var prepared = publication.PrepareAdvance(transaction.FinalEffects.RoomFactsChanged, false);
            var plan = catalogue is null ? null : await SharedRoomCommitPlan.PrepareAsync(db, transaction, prepared, cancellationToken);
            var history = await transaction.CommitAsync(() => publication.PublishCommitted(prepared), cancellationToken);
            var result = CreateResult(results) with { HistoryWarning = history.Warning };
            if (catalogue is null) return result;
            // Release the write scope before the common lifecycle-first projection.
            // A later independent write makes coverage unavailable, not a rollback.
            publication.Dispose();
            try { return result with { Shared = await catalogue.ReadCommittedMutationAsync(plan!) }; }
            catch (Exception failure)
            {
                logger.LogError(failure, "Global requirement validation committed but its affected room projection is unavailable.");
                return result;
            }
        }
        catch (Exception exception) when (ClassifySqlite(exception) is not null)
        {
            logger.LogWarning(exception, "Atomic global requirement validation was rejected by SQLite; no statuses were committed.");
            throw new RequirementValidationOperationException(ClassifySqlite(exception)!, exception);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Atomic global requirement validation failed; no statuses were committed.");
            throw;
        }

    }

    private static void Apply(ArchivableEntity row, RequirementBearingRowKind kind, bool? status, List<RequirementValidationRowResult> results)
    {
        var roomId = row switch
        {
            RoomTransition value => value.RoomId,
            SubroomConnection value => value.RoomId,
            CheckLocation value => value.RoomId,
            _ => throw new ArgumentOutOfRangeException(nameof(row))
        };
        var requirements = row switch
        {
            RoomTransition value => value.Requirements,
            SubroomConnection value => value.Requirements,
            CheckLocation value => value.Requirements,
            _ => throw new ArgumentOutOfRangeException(nameof(row))
        };
        switch (row)
        {
            case RoomTransition value when value.RequirementsParseSucceeded != status: value.RequirementsParseSucceeded = status; break;
            case SubroomConnection value when value.RequirementsParseSucceeded != status: value.RequirementsParseSucceeded = status; break;
            case CheckLocation value when value.RequirementsParseSucceeded != status: value.RequirementsParseSucceeded = status; break;
        }
        results.Add(new(kind, row.Id, roomId, requirements, status));
    }

    public async Task<RequirementValidationPreflightResult> RecheckRoomAsync(Guid roomId, CancellationToken cancellationToken = default)
    {
        using var publication = await publications.AcquireAsync(cancellationToken);
        var identity = await admission.AuthorAsync(cancellationToken);
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        await using var transaction = await LogicWriteScope.BeginAsync(db, publication, identity.Actor, cancellationToken);
        try
        {
            var activeRoom = await db.Rooms.AsNoTracking().Where(row => row.Id == roomId && !row.IsArchived)
                .Select(row => new RequirementValidationRoom(row.Id, row.ReferenceId)).SingleOrDefaultAsync(cancellationToken);
            if (activeRoom is null)
            {
                await transaction.FinalizeAsync(cancellationToken);
                var history = await transaction.CommitAsync(token: cancellationToken);
                return CreateResult([]) with { HistoryWarning = history.Warning };
            }

            var context = await LoadContextAsync(db, roomId, cancellationToken);
            var checks = await db.CheckLocations.Where(row => row.RoomId == roomId && !row.IsArchived && !row.Room.IsArchived).ToListAsync(cancellationToken);
            var transitions = await db.RoomTransitions.Where(row => row.RoomId == roomId && !row.IsArchived && !row.Room.IsArchived).ToListAsync(cancellationToken);
            var connections = await db.SubroomConnections.Where(row => row.RoomId == roomId && !row.IsArchived && !row.Room.IsArchived).ToListAsync(cancellationToken);

            var results = new List<RequirementValidationRowResult>(transitions.Count + connections.Count + checks.Count);
            foreach (var row in transitions)
                Apply(row, RequirementBearingRowKind.Transition, ValidateSafely(context, row.RoomId, row.Id, RequirementBearingRowKind.Transition, row.Requirements), results);
            foreach (var row in connections)
                Apply(row, RequirementBearingRowKind.Connection, ValidateSafely(context, row.RoomId, row.Id, RequirementBearingRowKind.Connection, row.Requirements), results);
            foreach (var row in checks)
                Apply(row, RequirementBearingRowKind.Check, ValidateSafely(context, row.RoomId, row.Id, RequirementBearingRowKind.Check, row.Requirements), results);

            using (db.SuppressAuditMetadata()) await db.SaveChangesAsync(cancellationToken);
            await transaction.FinalizeAsync(cancellationToken);
            var prepared = publication.PrepareAdvance(transaction.FinalEffects.RoomFactsChanged, false);
            var recorded = await transaction.CommitAsync(() => publication.PublishCommitted(prepared), cancellationToken);
            return CreateResult(results) with { HistoryWarning = recorded.Warning };
        }
        catch (Exception exception) when (ClassifySqlite(exception) is not null)
        {
            logger.LogWarning(exception, "Atomic current-room requirement validation was rejected by SQLite; no statuses were committed.");
            throw new RequirementValidationOperationException(ClassifySqlite(exception)!, exception);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Atomic current-room requirement validation failed; no statuses were committed.");
            throw;
        }
    }

    internal async Task<RequirementValidationContext> LoadContextAsync(LogicDbContext db, Guid owningRoomId, CancellationToken cancellationToken)
    {
        var predicates = await LoadPredicatesAsync(db, cancellationToken);
        var items = await LoadItemsAsync(db, cancellationToken);
        var countables = await LoadCountablesAsync(db, cancellationToken);
        var souls = await LoadSoulsAsync(db, cancellationToken);
        var crests = await LoadCrestsAsync(db, cancellationToken);
        var methods = await LoadMethodsAsync(db, cancellationToken);
        var rooms = await db.Rooms.AsNoTracking().Where(row => !row.IsArchived)
            .Select(row => new RequirementValidationRoom(row.Id, row.ReferenceId)).ToListAsync(cancellationToken);
        var checks = await db.CheckLocations.AsNoTracking().Where(row => !row.IsArchived && !row.Room.IsArchived)
            .Select(row => new RequirementValidationCheck(row.Id, row.RoomId, row.FriendlyName)).ToListAsync(cancellationToken);
        var explanations = await ExplanationReferenceReader.LoadAsync(db, owningRoomId, cancellationToken);
        return new(predicates, items, rooms, checks, countables, souls, crests, methods, explanations);
    }

    internal bool? ValidateSafely(RequirementValidationContext context, Guid roomId, Guid rowId,
        RequirementBearingRowKind kind, string requirements)
    {
        if (string.IsNullOrWhiteSpace(requirements)) return null;
        try
        {
            return ManagedRequirementValidator.Validate(requirements, roomId, context);
        }
        catch (Exception exception)
        {
            logger.LogError(exception,
                "Unexpected managed requirement validator fault for {Kind} {RowId} in room {RoomId}; status is unknown.",
                kind, rowId, roomId);
            return null;
        }
    }

    private static Task<List<RequirementValidationPredicate>> LoadPredicatesAsync(LogicDbContext db, CancellationToken token) =>
        db.RequirementPredicates.AsNoTracking().OrderBy(row => row.SortOrder).ThenBy(row => row.Id)
            .Select(row => new RequirementValidationPredicate(row.Id, row.InputSyntax, row.Aliases)).ToListAsync(token);

    private static Task<List<RequirementValidationItem>> LoadItemsAsync(LogicDbContext db, CancellationToken token) =>
        db.RequirementItems.AsNoTracking().OrderBy(row => row.SortOrder).ThenBy(row => row.Id)
            .Select(row => new RequirementValidationItem(row.Id, row.Aliases)).ToListAsync(token);

    private static RequirementValidationPreflightResult CreateResult(IReadOnlyList<RequirementValidationRowResult> rows) =>
        new(rows, rows.Count(row => row.Succeeded == true), rows.Count(row => row.Succeeded == false), rows.Count(row => row.Succeeded is null));

    private static Task<List<RequirementValidationItem>> LoadCountablesAsync(LogicDbContext db, CancellationToken token) =>
        db.RequirementCountables.AsNoTracking().OrderBy(row => row.SortOrder).ThenBy(row => row.Id)
            .Select(row => new RequirementValidationItem(row.Id, row.Aliases)).ToListAsync(token);

    private static Task<List<RequirementValidationItem>> LoadSoulsAsync(LogicDbContext db, CancellationToken token) =>
        db.RequirementSouls.AsNoTracking().OrderBy(row => row.SortOrder).ThenBy(row => row.Id)
            .Select(row => new RequirementValidationItem(row.Id, row.Aliases)).ToListAsync(token);

    private static Task<List<RequirementValidationItem>> LoadCrestsAsync(LogicDbContext db, CancellationToken token) =>
        db.RequirementCrests.AsNoTracking().OrderBy(row => row.SortOrder).ThenBy(row => row.Id)
            .Select(row => new RequirementValidationItem(row.Id, row.Aliases)).ToListAsync(token);

    private static Task<List<RequirementValidationItem>> LoadMethodsAsync(LogicDbContext db, CancellationToken token) =>
        db.RequirementMethods.AsNoTracking().OrderBy(row => row.SortOrder).ThenBy(row => row.Id)
            .Select(row => new RequirementValidationItem(row.Id, row.Aliases)).ToListAsync(token);

    private static string? ClassifySqlite(Exception exception)
    {
        var sqlite = exception as SqliteException ?? exception.InnerException as SqliteException;
        return sqlite?.SqliteErrorCode switch
        {
            5 or 6 => "The requirements database is busy or locked. Close another writer and try the recheck again.",
            8 => "The requirements database is read-only. Restore write access and try the recheck again.",
            10 or 14 => "The requirements database could not be written. Check that its folder is available and try again.",
            19 => "The requirements database rejected the status update. Reload the application and try again.",
            _ => null
        };
    }
}

internal sealed record RequirementValidationPredicate(Guid Id, string InputSyntax, string Aliases);
internal sealed record RequirementValidationItem(Guid Id, string Aliases);
internal sealed record RequirementValidationRoom(Guid Id, string ReferenceId);
internal sealed record RequirementValidationCheck(Guid Id, Guid RoomId, string FriendlyName);
internal sealed class RequirementValidationContext
{
    internal RequirementValidationContext(
        IEnumerable<RequirementValidationPredicate> predicates,
        IEnumerable<RequirementValidationItem> items,
        IEnumerable<RequirementValidationRoom> rooms,
        IEnumerable<RequirementValidationCheck> checks,
        IEnumerable<RequirementValidationItem> countables,
        IEnumerable<RequirementValidationItem> souls,
        IEnumerable<RequirementValidationItem> crests,
        IEnumerable<RequirementValidationItem> methods,
        ILookup<Guid, string> explanations)
    {
        Predicates = predicates.ToImmutableArray();
        Items = items.ToImmutableArray();
        Rooms = rooms.ToImmutableArray();
        Checks = checks.ToImmutableArray();
        Countables = countables.ToImmutableArray();
        Souls = souls.ToImmutableArray();
        Crests = crests.ToImmutableArray();
        Methods = methods.ToImmutableArray();
        try
        {
            Prepared = ManagedRequirementValidator.Prepare(Predicates, Items, Rooms, Checks, Countables, Souls, Crests, Methods, explanations);
        }
        catch (Exception exception)
        {
            PreparationFailure = ExceptionDispatchInfo.Capture(exception);
        }
    }

    internal ImmutableArray<RequirementValidationPredicate> Predicates { get; }
    internal ImmutableArray<RequirementValidationItem> Items { get; }
    internal ImmutableArray<RequirementValidationRoom> Rooms { get; }
    internal ImmutableArray<RequirementValidationCheck> Checks { get; }
    internal ImmutableArray<RequirementValidationItem> Countables { get; }
    internal ImmutableArray<RequirementValidationItem> Souls { get; }
    internal ImmutableArray<RequirementValidationItem> Crests { get; }
    internal ImmutableArray<RequirementValidationItem> Methods { get; }
    private ManagedRequirementValidator.PreparedContext? Prepared { get; }
    private ExceptionDispatchInfo? PreparationFailure { get; }

    internal ManagedRequirementValidator.PreparedContext GetPrepared()
    {
        PreparationFailure?.Throw();
        return Prepared!;
    }
}

internal static class ManagedRequirementValidator
{
    private static readonly HashSet<string> Difficulties = new(StringComparer.Ordinal) { "easy", "medium", "hard", "cbt", "intended" };
    private static readonly HashSet<string> Directions = new(StringComparer.Ordinal) { "left", "right", "up", "down", "both", "either", "any", "all" };

    internal static bool Validate(string source, Guid owningRoomId, RequirementValidationContext context) =>
        new Parser(source, owningRoomId, context.GetPrepared()).Parse();

    internal static PreparedContext Prepare(
        ImmutableArray<RequirementValidationPredicate> predicateRows,
        ImmutableArray<RequirementValidationItem> itemRows,
        ImmutableArray<RequirementValidationRoom> rooms,
        ImmutableArray<RequirementValidationCheck> checks,
        ImmutableArray<RequirementValidationItem> countableRows,
        ImmutableArray<RequirementValidationItem> soulRows,
        ImmutableArray<RequirementValidationItem> crestRows,
        ImmutableArray<RequirementValidationItem> methodRows,
        ILookup<Guid, string> explanations)
    {
        var predicates = predicateRows.SelectMany(predicate =>
        {
            if (!RequirementCatalogueLanguage.TryParsePersistedValue(predicate.InputSyntax, out var syntax))
                throw new InvalidOperationException($"Requirement predicate {predicate.Id} has unsupported input syntax.");
            if (!RequirementCatalogueLanguage.TryCanonicalizeAliases(predicate.Aliases, out var canonical, out var aliases, out _) ||
                !string.Equals(canonical, predicate.Aliases, StringComparison.Ordinal))
                throw new InvalidOperationException($"Requirement predicate {predicate.Id} has invalid or noncanonical aliases.");
            return aliases.Select(alias => new PreparedPredicate(syntax, alias, RequirementCatalogueLanguage.NormalizeIdentification(alias)));
        }).ToImmutableArray();
        var items = itemRows.SelectMany(item =>
        {
            if (!RequirementCatalogueLanguage.TryCanonicalizeAliases(item.Aliases, out var canonical, out var aliases, out _) ||
                !string.Equals(canonical, item.Aliases, StringComparison.Ordinal))
                throw new InvalidOperationException($"Requirement item {item.Id} has invalid or noncanonical aliases.");
            return aliases.Select(RequirementCatalogueLanguage.NormalizeIdentification);
        }).ToImmutableArray();
        EnsureUnique(predicates.Select(value => value.NormalizedAlias), "predicate");
        EnsureUnique(items, "item");
        var countables = PrepareTypedAliases(countableRows, "countable");
        var souls = PrepareTypedAliases(soulRows, "soul");
        var crests = PrepareTypedAliases(crestRows, "crest");
        var methods = PrepareTypedAliases(methodRows, "method");
        return new(predicates, items, rooms, checks, countables, souls, crests, methods, explanations);
    }

    private static ImmutableArray<string> PrepareTypedAliases(ImmutableArray<RequirementValidationItem> rows, string kind)
    {
        var prepared = rows.SelectMany(row =>
        {
            if (!RequirementCatalogueLanguage.TryCanonicalizeAliases(row.Aliases, out var canonical, out var aliases, out _) || canonical != row.Aliases)
                throw new InvalidOperationException($"Requirement {kind} {row.Id} has invalid or noncanonical aliases.");
            return aliases.Select(RequirementCatalogueLanguage.NormalizeIdentification);
        }).ToImmutableArray();
        EnsureUnique(prepared, kind);
        return prepared;
    }

    private static void EnsureUnique(IEnumerable<string> aliases, string kind)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        if (aliases.Any(alias => !found.Add(alias)))
            throw new InvalidOperationException($"The requirement {kind} catalogue contains a normalized alias collision.");
    }

    internal sealed record PreparedPredicate(RequirementInputSyntax Syntax, string Alias, string NormalizedAlias);
    internal sealed record PreparedContext(
        ImmutableArray<PreparedPredicate> Predicates,
        ImmutableArray<string> Items,
        ImmutableArray<RequirementValidationRoom> Rooms,
        ImmutableArray<RequirementValidationCheck> Checks,
        ImmutableArray<string> Countables,
        ImmutableArray<string> Souls,
        ImmutableArray<string> Crests,
        ImmutableArray<string> Methods,
        ILookup<Guid, string> Explanations);

    private sealed class Parser(string source, Guid owningRoomId, PreparedContext context)
    {
        private static readonly RequirementOperandSyntax.Slot[] AdjacentAtomSlices =
            [new("atom", false, false), new("atom", false, false)];
        private int position;

        internal bool Parse()
        {
            SkipWhitespace();
            return position < source.Length && ParseExpression(false) && position == source.Length;
        }

        private bool ParseExpression(bool grouped)
        {
            string? operatorKind = null;
            var hasOperand = false;
            while (true)
            {
                SkipWhitespace();
                if (position >= source.Length) return !grouped && hasOperand;
                if (source[position] == ')')
                {
                    if (!grouped || !hasOperand) return false;
                    position++;
                    return true;
                }
                if (hasOperand)
                {
                    var next = WordAt("AND") ? "AND" : WordAt("OR") ? "OR" : null;
                    if (next is null || operatorKind is not null && operatorKind != next) return false;
                    operatorKind = next;
                    position += next.Length;
                    SkipWhitespace();
                    if (position >= source.Length || source[position] == ')') return false;
                }

                var atomic = source[position] != '(';
                if (atomic)
                {
                    var start = position;
                    var bracketDepth = 0;
                    while (position < source.Length)
                    {
                        var character = source[position];
                        if (bracketDepth == 0 && (character is '(' or ')' || WordAt("AND") || WordAt("OR") || WordAt("SEE"))) break;
                        if (bracketDepth > 0 && WordAt("SEE")) return false;
                        if (character == '[') bracketDepth++;
                        if (character == ']') bracketDepth--;
                        if (bracketDepth < 0) return false;
                        position++;
                    }
                    if (bracketDepth != 0) return false;
                    if (!ValidateAtom(source[start..position])) return false;
                }
                else
                {
                    position++;
                    if (!ParseExpression(true)) return false;
                }
                hasOperand = true;
                SkipWhitespace();
                if (atomic && position < source.Length && source[position] == '(' && !ParseAnnotation()) return false;
                SkipWhitespace();
                if (WordAt("SEE"))
                {
                    position += 3;
                    var start = position;
                    var suffix = ExplanationReferenceReader.ScanSuffix(source, start, WordAt);
                    if (!suffix.Balanced || suffix.Repeated ||
                        !ExplanationRules.Resolves(context.Explanations, owningRoomId, source[start..suffix.End]))
                        return false;
                    position = suffix.End;
                }
            }
        }

        private bool ParseAnnotation()
        {
            position++;
            while (position < source.Length && source[position] != ')')
            {
                if (source[position] is '(' or '\\') return false;
                position++;
            }
            if (position >= source.Length) return false;
            position++;
            return true;
        }

        private bool ValidateAtom(string raw)
        {
            var text = raw.Trim();
            if (text.Length == 0) return false;
            var candidates = new List<bool>();
            var hasSuccessfulScopedOperand = CollectAtomCandidates(text, context.Predicates.AsSpan(), candidates);
            if (hasSuccessfulScopedOperand) return candidates.Count(resolved => resolved) == 1;
            if (candidates.Count <= 1) return candidates.Count == 1 && candidates[0];

            // A pair is evidence for discarding unresolved check guidance, never
            // a successful whole candidate. Only probe when the count can change.
            return candidates.Count(resolved => resolved) == 1 && HasDod1AdjacentPair(text);
        }

        private bool CollectAtomCandidates(string text, ReadOnlySpan<PreparedPredicate> predicates, List<bool> candidates)
        {
            var normalized = RequirementCatalogueLanguage.NormalizeIdentification(text);
            var hasSuccessfulScopedOperand = false;
            foreach (var predicate in predicates)
            {
                if (RequirementOperandSyntax.UsesOperands(predicate.Syntax))
                {
                    var previousCount = candidates.Count;
                    AddOperandCandidates(text, predicate, candidates);
                    if ((predicate.Syntax is RequirementInputSyntax.RequiredDifficultyThenPredicateThenSoulThenOptionalQuantity
                        or RequirementInputSyntax.RequiredDifficultyThenPredicateThenOptionalDirection) &&
                        candidates.Count > previousCount) hasSuccessfulScopedOperand = true;
                    continue;
                }
                if (text.IndexOfAny(['[', ']', ',']) >= 0) continue;
                switch (predicate.Syntax)
                {
                    case RequirementInputSyntax.PredicateOnly:
                        if (normalized == predicate.NormalizedAlias) candidates.Add(true);
                        break;
                    case RequirementInputSyntax.OptionalDifficultyThenPredicate:
                        if (normalized == predicate.NormalizedAlias || HasLeadingValue(normalized, predicate.NormalizedAlias, Difficulties)) candidates.Add(true);
                        break;
                    case RequirementInputSyntax.RequiredDifficultyThenPredicate:
                        if (HasLeadingValue(normalized, predicate.NormalizedAlias, Difficulties)) candidates.Add(true);
                        break;
                    case RequirementInputSyntax.PredicateThenItem:
                        if (TryRemainder(normalized, predicate.NormalizedAlias, out var item))
                            candidates.AddRange(context.Items.Where(alias => alias == item).Select(_ => true));
                        break;
                    case RequirementInputSyntax.PredicateThenQuantity:
                        if (TryRemainder(normalized, predicate.NormalizedAlias, out var quantity) &&
                            (quantity == "0" || quantity.Length > 0 && quantity[0] is >= '1' and <= '9' &&
                             quantity.All(character => character is >= '0' and <= '9')))
                            candidates.Add(true);
                        break;
                    case RequirementInputSyntax.PredicateThenCheck:
                        var prefix = PrefixLength(text, predicate.Alias);
                        if (prefix >= 0 && TryDependency(text[prefix..], owningRoomId, out var resolved)) candidates.Add(resolved);
                        break;
                    case RequirementInputSyntax.PredicateThenQuantityThenCountable:
                        var countPrefix = PrefixLength(text, predicate.Alias);
                        if (countPrefix >= 0 && RequirementTypedQuantity.TryRead(text[countPrefix..], out _, out var countable))
                            candidates.AddRange(context.Countables.Where(alias => alias == RequirementCatalogueLanguage.NormalizeIdentification(countable)).Select(_ => true));
                        break;
                    case RequirementInputSyntax.PredicateThenCountableThenQuantity:
                        var countableFirstPrefix = PrefixLength(text, predicate.Alias);
                        if (countableFirstPrefix >= 0 && RequirementTypedQuantity.TryReadLast(text[countableFirstPrefix..], out _, out var countableFirst))
                            candidates.AddRange(context.Countables.Where(alias => alias == RequirementCatalogueLanguage.NormalizeIdentification(countableFirst)).Select(_ => true));
                        break;
                    default:
                        throw new ArgumentOutOfRangeException();
                }
            }
            return hasSuccessfulScopedOperand;
        }

        private bool HasDod1AdjacentPair(string text)
        {
            var dod1 = context.Predicates.Where(predicate =>
                predicate.Syntax == RequirementInputSyntax.RequiredDifficultyThenPredicateThenOptionalDirection).ToArray();
            if (dod1.Length == 0) return false;

            var nonCheck = context.Predicates.Where(predicate => predicate.Syntax != RequirementInputSyntax.PredicateThenCheck).ToArray();
            var matches = new List<bool>();
            // Reuse outside-list whitespace cuts; the two slices are not a new
            // input syntax. Each must match independently as a non-check atom.
            foreach (var slices in RequirementOperandSyntax.Partitions(text, AdjacentAtomSlices))
            {
                if ((Matches(slices[0], dod1) && Matches(slices[1], nonCheck)) ||
                    (Matches(slices[1], dod1) && Matches(slices[0], nonCheck)))
                    return true;
            }
            return false;

            bool Matches(string slice, ReadOnlySpan<PreparedPredicate> predicates)
            {
                matches.Clear();
                CollectAtomCandidates(slice, predicates, matches);
                return matches.Count != 0;
            }
        }

        private void AddOperandCandidates(string text, PreparedPredicate predicate, List<bool> candidates)
        {
            var slots = RequirementOperandSyntax.Describe(predicate.Syntax);
            // Scoped to this managed predicate alias, never to outputs or the whole expression.
            var interpretations = new HashSet<string>(StringComparer.Ordinal);
            foreach (var parts in RequirementOperandSyntax.Partitions(text, slots))
            {
                var complete = true;
                var identities = new List<string>();
                for (var index = 0; index < slots.Count && complete; index++)
                {
                    var slot = slots[index];
                    if (slot.Role == "quantity")
                    {
                        complete = RequirementOperandSyntax.TryQuantity(parts[index], slot.Optional, out _);
                        // Omitted and explicit quantities are distinct interpretations even when
                        // they format alike; only ignored identity punctuation allocations collapse.
                        identities.Add(parts[index].Trim());
                        continue;
                    }
                    if (!RequirementOperandSyntax.TryValues(parts[index], slot, out var values)) { complete = false; break; }
                    identities.Add(string.Join('\u001f', values.Select(RequirementCatalogueLanguage.NormalizeIdentification)));
                    foreach (var value in values)
                    {
                        var identity = RequirementCatalogueLanguage.NormalizeIdentification(value);
                        complete = slot.Role switch
                        {
                            "predicate" => identity == predicate.NormalizedAlias,
                            "difficulty" => Difficulties.Contains(identity),
                            "direction" => parts[index].Length == 0 && slot.Optional || Directions.Contains(identity),
                            "soul" => context.Souls.Count(alias => alias == identity) == 1,
                            "method" => context.Methods.Count(alias => alias == identity) == 1,
                            "crest" => parts[index].Length == 0 && slot.Optional || context.Crests.Count(alias => alias == identity) == 1,
                            _ => throw new InvalidOperationException("Unexpected operand in an approved list-bearing shape.")
                        };
                        if (!complete) break;
                    }
                }
                // Identity contains only letters/digits/spaces; separators retain slot and ordered-entry boundaries.
                // Different allocations of ignored punctuation are one interpretation, not list deduplication.
                if (complete && interpretations.Add(string.Join('\u001e', identities))) candidates.Add(true);
            }
        }

        private bool TryDependency(string remainder, Guid roomId, out bool resolved)
        {
            resolved = false;
            var operand = remainder.TrimStart();
            if (operand.Length == 0) return false;
            var qualifiers = FindQualifiers(operand);
            if (qualifiers.Any(value => value.Word == "GLOBAL")) return false;
            Guid? targetRoom = roomId;
            string checkName;
            if (qualifiers.Count == 0) checkName = operand;
            else if (qualifiers.Count == 1 && qualifiers[0].Word == "THE" && qualifiers[0].Index == 0)
            {
                targetRoom = null;
                checkName = operand[3..].TrimStart();
            }
            else if (qualifiers.Count == 1 && qualifiers[0].Word == "IN" && qualifiers[0].Index > 0)
            {
                var qualifier = qualifiers[0];
                checkName = operand[..qualifier.Index].TrimEnd();
                var roomText = operand[(qualifier.Index + 2)..].TrimStart();
                if (checkName.Length == 0 || roomText.Length == 0) return false;
                var roomMatches = context.Rooms.Where(room => RequirementCatalogueLanguage.NormalizeIdentification(room.ReferenceId) == RequirementCatalogueLanguage.NormalizeIdentification(roomText)).ToArray();
                if (roomMatches.Length != 1) return true;
                targetRoom = roomMatches[0].Id;
            }
            else return false;
            if (checkName.Trim().Length == 0) return false;
            var identity = RequirementCatalogueLanguage.NormalizeIdentification(checkName);
            resolved = context.Checks.Count(check => (targetRoom is null || check.RoomId == targetRoom) &&
                RequirementCatalogueLanguage.NormalizeIdentification(check.FriendlyName) == identity) == 1;
            return true;
        }

        private static List<(string Word, int Index)> FindQualifiers(string text)
        {
            var result = new List<(string, int)>();
            for (var index = 0; index < text.Length; index++)
                foreach (var word in new[] { "IN", "THE", "GLOBAL" })
                    if (WordAt(text, word, index)) { result.Add((word, index)); index += word.Length - 1; break; }
            return result;
        }

        private bool WordAt(string word) => WordAt(source, word, position);
        private static bool WordAt(string text, string word, int index) => index + word.Length <= text.Length &&
            text.AsSpan(index, word.Length).SequenceEqual(word) &&
            !IsIdentificationRuneBefore(text, index) &&
            !IsIdentificationRuneAt(text, index + word.Length);

        private static bool IsIdentificationRuneBefore(string text, int index) => index > 0 &&
            Rune.DecodeLastFromUtf16(text.AsSpan(0, index), out var rune, out _) == OperationStatus.Done &&
            IsIdentificationRune(rune);

        private static bool IsIdentificationRuneAt(string text, int index) => index < text.Length &&
            Rune.DecodeFromUtf16(text.AsSpan(index), out var rune, out _) == OperationStatus.Done &&
            IsIdentificationRune(rune);

        private static bool IsIdentificationRune(Rune rune) =>
            Rune.IsLetter(rune) || Rune.GetUnicodeCategory(rune) == UnicodeCategory.DecimalDigitNumber;

        private static int PrefixLength(string text, string alias)
        {
            var target = RequirementCatalogueLanguage.NormalizeIdentification(alias);
            for (var end = 1; end <= text.Length; end++)
                if (RequirementCatalogueLanguage.NormalizeIdentification(text[..end]) == target &&
                    (end == text.Length || char.IsWhiteSpace(text[end]))) return end;
            return -1;
        }

        private static bool HasLeadingValue(string value, string alias, IReadOnlySet<string> values)
        {
            var split = value.IndexOf(' ');
            return split > 0 && values.Contains(value[..split]) && value[(split + 1)..] == alias;
        }

        private static bool TryRemainder(string value, string alias, out string remainder)
        {
            var prefix = alias + " ";
            if (value.StartsWith(prefix, StringComparison.Ordinal)) { remainder = value[prefix.Length..]; return true; }
            remainder = string.Empty;
            return false;
        }

        private void SkipWhitespace()
        {
            while (position < source.Length && char.IsWhiteSpace(source[position])) position++;
        }
    }
}
