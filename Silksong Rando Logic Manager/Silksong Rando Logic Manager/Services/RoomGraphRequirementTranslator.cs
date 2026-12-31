using System.Buffers;
using System.Globalization;
using System.Text;
using SilksongRandoLogicManager.Contracts;

namespace Silksong_Rando_Logic_Manager.Services;

internal sealed record RoomGraphPredicateDefinition(Guid Id, string Name, RequirementInputSyntax Syntax, string OutputSyntax, IReadOnlyList<string> Aliases);
internal sealed record RoomGraphItemDefinition(Guid Id, string Name, string OutputValue, IReadOnlyList<string> Aliases);
internal sealed record RoomGraphRequirementRoom(Guid Id, string ReferenceId);
internal sealed record RoomGraphRequirementCheck(Guid Id, Guid RoomId, string FriendlyName, string? LocationId);
internal sealed record RoomGraphTranslationContext(
    IReadOnlyList<RoomGraphPredicateDefinition> Predicates,
    IReadOnlyList<RoomGraphItemDefinition> Items,
    IReadOnlyList<RoomGraphRequirementRoom> Rooms,
    IReadOnlyList<RoomGraphRequirementCheck> Checks,
    IReadOnlyList<RoomGraphItemDefinition> Countables,
    IReadOnlyList<RoomGraphItemDefinition> Souls,
    IReadOnlyList<RoomGraphItemDefinition> Crests,
    IReadOnlyList<RoomGraphItemDefinition> Methods,
    ILookup<Guid, string> Explanations);

internal static class RoomGraphRequirementTranslator
{
    internal static AuditRequirement RecognizeForAudit(string source, Guid roomId, RoomGraphTranslationContext context)
    {
        if (string.IsNullOrWhiteSpace(source)) return new(source, null, ["requirement is blank"]);
        var parsed = new Parser(source, roomId, context).Parse();
        return new(source, parsed.Node is null ? null : Project(parsed.Node), parsed.Reasons);
    }

    private static AuditExpression Project(Node node) => node switch
    {
        AtomNode { Evidence: { } evidence } => evidence,
        AndNode and => new AuditBoolean(true, Project(and.Left), Project(and.Right)),
        OrNode or => new AuditBoolean(false, Project(or.Left), Project(or.Right)),
        ExplainedNode explained => Project(explained.Operand),
        NotedNode noted => Project(noted.Operand),
        _ => throw new InvalidOperationException("Successful recognition has no audit evidence.")
    };
    internal static RoomGraphRequirement Translate(string source, Guid owningRoomId, RoomGraphTranslationContext context, PreparedRuleEvidence? evidence = null)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            const string blank = "requirement is blank";
            evidence?.UnreadableReasons.Add(new(blank));
            return Unresolved(source, blank);
        }
        var parser = new Parser(source, owningRoomId, context, evidence);
        var parsed = parser.Parse();
        if (parsed.Node is null) return new(source, "unresolved", [], parsed.Reasons, null);

        var dnf = Lower(parsed.Node);
        var rule = ProjectRule(parsed.Node);
        if (Underlying(parsed.Node) is AtomNode { Value: "none" }) return new(source, "none", [[]], [], rule);
        return new(source, "expression", dnf, [], rule);
    }

    private static RoomGraphRequirement Unresolved(string raw, string reason) => new(raw, "unresolved", [], [reason], null);

    private static Node Underlying(Node node)
    {
        while (true)
            switch (node)
            {
                case ExplainedNode explained: node = explained.Operand; break;
                case NotedNode noted: node = noted.Operand; break;
                default: return node;
            }
    }

    private static IReadOnlyList<IReadOnlyList<string>> Lower(Node node) => node switch
    {
        AtomNode atom => [[atom.Value]],
        OrNode or => [.. Lower(or.Left), .. Lower(or.Right)],
        AndNode and => Lower(and.Left).SelectMany(left => Lower(and.Right).Select(right =>
            (IReadOnlyList<string>)[.. left, .. right])).ToArray(),
        ExplainedNode explained => Lower(explained.Operand),
        NotedNode noted => Lower(noted.Operand),
        _ => throw new ArgumentOutOfRangeException(nameof(node))
    };

    private static RoomGraphRule ProjectRule(Node node) => node switch
    {
        AtomNode atom => new RoomGraphRuleAtom(atom.Value),
        NotedNode noted => ProjectRule(noted.Operand) with { Note = noted.Note },
        ExplainedNode explained => Attach(ProjectRule(explained.Operand), explained.Reference),
        AndNode => ProjectGroup(node, RoomGraphRuleGroupKind.And),
        OrNode => ProjectGroup(node, RoomGraphRuleGroupKind.Or),
        _ => throw new ArgumentOutOfRangeException(nameof(node))
    };

    private static RoomGraphRule Attach(RoomGraphRule rule, string reference) =>
        rule.Explanation is null ? rule with { Explanation = reference }
            : new RoomGraphRuleGroup(RoomGraphRuleGroupKind.Group, [rule]) { Explanation = reference };

    private static RoomGraphRuleGroup ProjectGroup(Node node, RoomGraphRuleGroupKind kind)
    {
        // Splice only naked same-operator nodes. Annotation wrappers stop the
        // walk, so an authored list or Boolean operand with metadata stays whole.
        var pending = new Stack<Node>();
        var children = new List<RoomGraphRule>();
        pending.Push(node);
        while (pending.TryPop(out var child))
            switch (child)
            {
                case AndNode conjunction when kind == RoomGraphRuleGroupKind.And:
                    pending.Push(conjunction.Right);
                    pending.Push(conjunction.Left);
                    break;
                case OrNode disjunction when kind == RoomGraphRuleGroupKind.Or:
                    pending.Push(disjunction.Right);
                    pending.Push(disjunction.Left);
                    break;
                default:
                    children.Add(ProjectRule(child));
                    break;
            }
        return new(kind, children);
    }

    private abstract record Node;
    private sealed record AtomNode(string Value, AuditAtom? Evidence = null) : Node;
    private sealed record AndNode(Node Left, Node Right) : Node;
    private sealed record OrNode(Node Left, Node Right) : Node;
    private sealed record InvalidAtom : Node;
    private sealed record ExplainedNode(Node Operand, string Reference) : Node;
    private sealed record NotedNode(Node Operand, string Note) : Node;
    private sealed record ParseResult(Node? Node, IReadOnlyList<string> Reasons);
    private sealed record AtomCandidate(Node? Output, string? Failure, PreparedDependencyFailure? DependencyFailure = null);

    private sealed class Parser(string source, Guid owningRoomId, RoomGraphTranslationContext context, PreparedRuleEvidence? evidence = null)
    {
        private static readonly HashSet<string> Difficulties = new(StringComparer.Ordinal) { "easy", "medium", "hard", "cbt", "intended" };
        private static readonly HashSet<string> Directions = new(StringComparer.Ordinal) { "left", "right", "up", "down", "both", "either", "any", "all" };
        private int position;
        private int atomStart;
        private int atomLength;
        private readonly List<string> reasons = [];
        private string[]? firstRecoverableFailure;
        private enum AnnotationResult { Valid, Blank, Unsafe }

        private void AddReason(string reason, PreparedDependencyFailure? dependencyFailure = null)
        {
            reasons.Add(reason);
            if (evidence is null) return;
            if (dependencyFailure is { Problem: PreparedDependencyProblem.MissingCheck }) evidence.MissingChecks.Add(dependencyFailure);
            else evidence.UnreadableReasons.Add(new(reason, dependencyFailure?.Operand, dependencyFailure?.RelatedRoom));
        }

        internal ParseResult Parse()
        {
            SkipWhitespace();
            var node = ParseExpression(false);
            SkipWhitespace();
            if (node is not null && position != source.Length)
            {
                AddReason(source[position] == ')' ? "unmatched closing parenthesis" : $"unexpected text near: {source[position..].Trim()}");
                node = null;
            }
            if (evidence is not null && node is null && position < source.Length)
                evidence.UninspectedSyntax ??= reasons.LastOrDefault();
            return firstRecoverableFailure is not null ? new(null, firstRecoverableFailure) : new(node, reasons.Count == 0 ? [] : reasons);
        }

        private Node? ParseExpression(bool grouped)
        {
            var left = ParseOperand(grouped);
            if (left is null) return null;
            string? operatorKind = null;
            while (true)
            {
                SkipWhitespace();
                if (position >= source.Length)
                {
                    if (grouped) AddReason("mismatched parentheses");
                    return grouped ? null : left;
                }
                if (source[position] == ')')
                {
                    if (!grouped) return left;
                    position++;
                    return left;
                }

                var next = WordAt("AND") ? "AND" : WordAt("OR") ? "OR" : null;
                if (next is null)
                {
                    AddReason($"missing Boolean operator near: {source[position..].Trim()}");
                    return null;
                }
                if (operatorKind is not null && operatorKind != next)
                {
                    AddReason("mixed AND and OR require parentheses");
                    return null;
                }
                operatorKind = next;
                position += next.Length;
                SkipWhitespace();
                if (position >= source.Length || source[position] == ')')
                {
                    AddReason($"Boolean operator {next} is missing its right operand");
                    return null;
                }
                var right = ParseOperand(grouped);
                if (right is null) return null;
                left = next == "AND" ? new AndNode(left, right) : new OrNode(left, right);
            }
        }

        private Node? ParseOperand(bool grouped)
        {
            SkipWhitespace();
            if (position >= source.Length)
            {
                AddReason("requirement expression is incomplete");
                return null;
            }
            if (source[position] == ')')
            {
                AddReason("empty Boolean group or missing operand");
                return null;
            }
            if (source[position] == '(')
            {
                position++;
                var failuresBefore = reasons.Count;
                var group = ParseExpression(true);
                return group is null ? null : ParseExplanation(group, reasons.Count == failuresBefore, grouped);
            }

            var start = position;
            var bracketDepth = 0;
            while (position < source.Length)
            {
                var character = source[position];
                if (bracketDepth == 0 && (character is '(' or ')' || WordAt("AND") || WordAt("OR") || WordAt("SEE"))) break;
                if (bracketDepth > 0 && WordAt("SEE")) { UntrustedBoundary("SEE must follow a complete operand, not a list entry."); return null; }
                if (character == '[') bracketDepth++;
                if (character == ']') bracketDepth--;
                if (bracketDepth < 0) { UntrustedBoundary("unmatched list delimiter"); return null; }
                position++;
            }
            if (bracketDepth != 0) { UntrustedBoundary("unmatched list delimiter"); return null; }
            var raw = source[start..position].Trim();
            atomStart = start;
            atomLength = raw.Length;
            var boundAtom = TranslateAtom(raw);
            var atom = boundAtom;
            if (atom is null)
            {
                // Keep the canonical first failure. For prepared evidence only,
                // continue along the same grammar from this delimited operand.
                if (evidence is null || raw.Length == 0) return null;
                firstRecoverableFailure ??= reasons.ToArray();
                atom = new InvalidAtom();
            }
            else if (evidence is not null) ObserveDependencies(atom, evidence);

            SkipWhitespace();
            if (position < source.Length && source[position] == '(')
            {
                var annotation = ParseAnnotation(out var note);
                if (annotation == AnnotationResult.Unsafe) return null;
                if (annotation == AnnotationResult.Blank)
                {
                    if (evidence is null) return null;
                    // The closing delimiter was consumed. Continue only to
                    // observe evidence; this operand still rejects the rule.
                    firstRecoverableFailure ??= reasons.ToArray();
                    atom = new InvalidAtom();
                }
                else if (atom is not InvalidAtom) atom = new NotedNode(atom, note!);
            }
            var operand = ParseExplanation(atom, atom is not InvalidAtom, grouped);
            // Only a uniquely bound application with a safe local endpoint
            // supplies Pogo evidence. A later rejected sibling cannot undo it.
            if (evidence is not null && boundAtom is not null && operand is not (null or InvalidAtom) && HasOperandEndpoint(grouped))
                ObservePogoUses(boundAtom, evidence.PogoUses);
            return operand;
        }

        private Node? ParseExplanation(Node operand, bool completeOperand, bool grouped)
        {
            var beforeWhitespace = position;
            SkipWhitespace();
            if (!WordAt("SEE")) return operand;
            var keywordStart = position;
            position += 3;
            var referenceStart = position;
            var scan = ExplanationReferenceReader.ScanSuffix(source, referenceStart, WordAt);
            position = scan.End;
            if (!scan.Balanced)
            {
                UntrustedBoundary("Unbalanced parentheses in SEE Reference.");
                return null;
            }
            var reference = source[referenceStart..position].Trim();
            var matchedReference = scan.Repeated ? null
                : ExplanationRules.FindUniqueReference(context.Explanations, owningRoomId, reference);
            var failure = scan.Repeated ? "Repeated SEE attachment on one operand."
                : reference.Length == 0 ? "SEE is missing its Reference."
                : matchedReference is null
                    ? $"SEE Reference '{reference}' does not identify exactly one active Explanation in this room." : null;
            if (failure is not null)
            {
                AddReason(failure);
                if (evidence is null) return null;
                firstRecoverableFailure ??= reasons.ToArray();
                return new InvalidAtom();
            }
            // A delimited bad operand may be traversed for later evidence;
            // its own suffix is not a recognized attachment.
            if (!completeOperand) return operand;
            // Keep the suffix scoped to this source operand through recognition;
            // executable projections explicitly traverse only Operand.
            var suffixEnd = referenceStart + source.AsSpan(referenceStart, position - referenceStart).TrimEnd().Length;
            if (HasOperandEndpoint(grouped))
                evidence?.RecognizedExplanationSuffixes.Add(new(beforeWhitespace..suffixEnd, keywordStart..suffixEnd, matchedReference!));
            return new ExplainedNode(operand, matchedReference!);
        }

        // AND/OR proves a local endpoint independently of later operands. At a
        // tail, a group needs its own close and the root needs EOF; e.g. a SEE
        // literal's balanced parentheses do not close the surrounding group.
        private bool HasOperandEndpoint(bool grouped) => position == source.Length ? !grouped
            : source[position] == ')' ? grouped : WordAt("AND") || WordAt("OR");

        private void UntrustedBoundary(string reason)
        {
            AddReason(reason);
            if (evidence is not null) evidence.UninspectedSyntax ??= reason;
        }

        private static void ObserveDependencies(Node atom, PreparedRuleEvidence evidence)
        {
            switch (atom)
            {
                case AtomNode { Value: var value } when value.StartsWith("dependency:", StringComparison.Ordinal):
                    evidence.ResolvedIds.Add(value["dependency:".Length..]);
                    break;
                case OrNode alternative:
                    ObserveDependencies(alternative.Left, evidence);
                    ObserveDependencies(alternative.Right, evidence);
                    break;
            }
        }

        private static void ObservePogoUses(Node atom, List<PreparedPogoUse> uses)
        {
            switch (atom)
            {
                case AtomNode { Evidence: { } binding } when PreparedPogoUse.MatchesTemplate(binding.Signature):
                    var difficulty = binding.Operands.FirstOrDefault(x => x.Role == "difficulty")?.Value;
                    if (difficulty is null) break; // Valid difficulty-free applications are exempt.
                    foreach (var operand in binding.Operands)
                        if (operand.Role == "soul" && operand.Id is { } id)
                            uses.Add(new(id, difficulty));
                    break;
                case OrNode alternative:
                    ObservePogoUses(alternative.Left, uses);
                    ObservePogoUses(alternative.Right, uses);
                    break;
            }
        }

        private AnnotationResult ParseAnnotation(out string? note)
        {
            note = null;
            position++;
            var start = position;
            while (position < source.Length && source[position] != ')')
            {
                if (source[position] is '(' or '\\')
                {
                    UntrustedBoundary("annotation must be plain, nonnested text without backslash escaping");
                    return AnnotationResult.Unsafe;
                }
                position++;
            }
            if (position >= source.Length)
            {
                UntrustedBoundary("mismatched annotation parenthesis");
                return AnnotationResult.Unsafe;
            }
            var content = source.AsSpan(start, position - start);
            position++;
            if (content.IsWhiteSpace())
            {
                AddReason("annotation is blank");
                return AnnotationResult.Blank;
            }
            note = content.ToString();
            return AnnotationResult.Valid;
        }

        private Node? TranslateAtom(string raw)
        {
            if (raw.Length == 0)
            {
                AddReason("requirement atom is blank");
                return null;
            }
            var normalized = RequirementCatalogueLanguage.NormalizeIdentification(raw);
            var candidates = new List<AtomCandidate>();
            foreach (var predicate in context.Predicates)
                foreach (var alias in predicate.Aliases)
                    AddCandidate(predicate, alias, raw, normalized, candidates);

            var successful = candidates.Where(candidate => candidate.Output is not null && candidate.Failure is null).ToArray();
            if (successful.Length == 1) return successful[0].Output!;
            if (successful.Length > 1)
            {
                AddReason($"ambiguous requirement atom: {raw}");
                return null;
            }
            if (candidates.Count == 0)
            {
                AddReason(raw.IndexOfAny(['[', ']', ',']) >= 0
                    ? $"invalid or unrecognized operand-list application (check selected list markers and operand order): {raw}"
                    : $"unrecognized predicate: {raw}");
                return null;
            }
            foreach (var candidate in candidates)
                if (candidate.Failure is { } failure)
                    AddReason(failure, candidate.DependencyFailure);
            return null;
        }

        private void AddCandidate(RoomGraphPredicateDefinition predicate, string alias, string raw, string normalized, List<AtomCandidate> candidates)
        {
            if (RequirementOperandSyntax.UsesOperands(predicate.Syntax))
            {
                AddOperandCandidates(predicate, alias, raw, candidates);
                return;
            }
            if (raw.IndexOfAny(['[', ']', ',']) >= 0) return;
            var normalizedAlias = RequirementCatalogueLanguage.NormalizeIdentification(alias);
            RequirementAtomFormatArguments arguments = new();
            var operands = new List<AuditOperand>();
            Guid? dependencyId = null;
            PreparedDependencyFailure? dependencyFailure = null;
            string? failure = null;
            var matched = false;
            switch (predicate.Syntax)
            {
                case RequirementInputSyntax.PredicateOnly:
                    matched = normalized == normalizedAlias;
                    break;
                case RequirementInputSyntax.OptionalDifficultyThenPredicate:
                    matched = normalized == normalizedAlias;
                    if (!matched && TryLeading(normalized, normalizedAlias, out var optionalDifficulty))
                    {
                        matched = true;
                        if (Difficulties.Contains(optionalDifficulty)) arguments = arguments with { Difficulty = optionalDifficulty };
                        else failure = $"invalid modifier: {optionalDifficulty}";
                    }
                    break;
                case RequirementInputSyntax.RequiredDifficultyThenPredicate:
                    if (normalized == normalizedAlias) { matched = true; failure = $"required difficulty is missing for: {raw}"; }
                    else if (TryLeading(normalized, normalizedAlias, out var requiredDifficulty))
                    {
                        matched = true;
                        if (Difficulties.Contains(requiredDifficulty)) arguments = arguments with { Difficulty = requiredDifficulty };
                        else failure = $"invalid modifier: {requiredDifficulty}";
                    }
                    break;
                case RequirementInputSyntax.PredicateThenItem:
                    if (normalized == normalizedAlias) { matched = true; failure = $"required item is missing for: {raw}"; }
                    else if (TryRemainder(normalized, normalizedAlias, out var itemText))
                    {
                        matched = true;
                        var items = context.Items.Where(item => item.Aliases.Any(value => RequirementCatalogueLanguage.NormalizeIdentification(value) == itemText)).ToArray();
                        if (items.Length == 1) { arguments = arguments with { ItemOutputValue = items[0].OutputValue }; operands.Add(new("item", items[0].Id, items[0].OutputValue, raw)); }
                        else failure = items.Length == 0 ? $"unrecognized item: {itemText}" : $"ambiguous item: {itemText}";
                    }
                    break;
                case RequirementInputSyntax.PredicateThenQuantity:
                    if (normalized == normalizedAlias) { matched = true; failure = $"required quantity is missing for: {raw}"; }
                    else if (TryRemainder(normalized, normalizedAlias, out var quantityText))
                    {
                        matched = true;
                        // Preserve leading-zero positive values here, but only normalized "0" spells zero.
                        if (quantityText.Length > 0 && quantityText.All(value => value is >= '0' and <= '9') &&
                            int.TryParse(quantityText, NumberStyles.None, CultureInfo.InvariantCulture, out var quantity) &&
                            (quantity > 0 || quantityText == "0"))
                            arguments = arguments with { Quantity = quantity };
                        else failure = $"invalid normalized quantity ('0' or a positive Int32 expected): {quantityText}";
                    }
                    break;
                case RequirementInputSyntax.PredicateThenCheck:
                    var prefix = PrefixLength(raw, alias);
                    if (prefix >= 0)
                    {
                        matched = true;
                        var dependency = ResolveDependency(raw[prefix..]);
                        arguments = arguments with { CheckGraphId = dependency.LocationId };
                        dependencyId = dependency.CheckId;
                        dependencyFailure = dependency.Failure;
                        failure = dependencyFailure?.Cause;
                    }
                    break;
                case RequirementInputSyntax.PredicateThenQuantityThenCountable:
                    var countPrefix = PrefixLength(raw, alias);
                    if (countPrefix >= 0)
                    {
                        matched = true;
                        if (!RequirementTypedQuantity.TryRead(raw[countPrefix..], out var count, out var countableText))
                            failure = $"a canonical nonnegative Int32 quantity and countable are required for: {raw}";
                        else
                        {
                            var identity = RequirementCatalogueLanguage.NormalizeIdentification(countableText);
                            var countables = context.Countables.Where(countable => countable.Aliases.Any(value => RequirementCatalogueLanguage.NormalizeIdentification(value) == identity)).ToArray();
                            if (countables.Length == 1) { arguments = arguments with { Quantity = count, CountableOutputValue = countables[0].OutputValue }; operands.Add(new("countable", countables[0].Id, countables[0].OutputValue, countableText)); }
                            else failure = countables.Length == 0 ? $"unrecognized countable: {countableText}" : $"ambiguous countable: {countableText}";
                        }
                    }
                    break;
                case RequirementInputSyntax.PredicateThenCountableThenQuantity:
                    var countableFirstPrefix = PrefixLength(raw, alias);
                    if (countableFirstPrefix >= 0)
                    {
                        matched = true;
                        if (!RequirementTypedQuantity.TryReadLast(raw[countableFirstPrefix..], out var finalCount, out var countableFirstText))
                            failure = $"a countable and final canonical nonnegative Int32 quantity are required for: {raw}";
                        else
                        {
                            var countableFirstIdentity = RequirementCatalogueLanguage.NormalizeIdentification(countableFirstText);
                            var countableFirstMatches = context.Countables.Where(countable => countable.Aliases.Any(value => RequirementCatalogueLanguage.NormalizeIdentification(value) == countableFirstIdentity)).ToArray();
                            if (countableFirstMatches.Length == 1) { arguments = arguments with { Quantity = finalCount, CountableOutputValue = countableFirstMatches[0].OutputValue }; operands.Add(new("countable", countableFirstMatches[0].Id, countableFirstMatches[0].OutputValue, countableFirstText)); }
                            else failure = countableFirstMatches.Length == 0 ? $"unrecognized countable: {countableFirstText}" : $"ambiguous countable: {countableFirstText}";
                        }
                    }
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }
            if (!matched) return;
            if (failure is not null) { candidates.Add(new(null, failure, dependencyFailure)); return; }
            try { candidates.Add(new(MakeAtom(predicate, arguments, operands, dependencyId), null)); }
            catch (Exception exception) { candidates.Add(new(null, $"predicate '{predicate.Name}' could not format its output: {exception.Message}")); }
        }

        private void AddOperandCandidates(RoomGraphPredicateDefinition predicate, string alias, string raw, List<AtomCandidate> candidates)
        {
            var slots = RequirementOperandSyntax.Describe(predicate.Syntax);
            // Keep distinct managed aliases/definitions and typed identities even when outputs coincide.
            var interpretations = new HashSet<string>(StringComparer.Ordinal);
            foreach (var parts in RequirementOperandSyntax.Partitions(raw, slots))
            {
                var predicateIndex = slots.ToList().FindIndex(slot => slot.Role == "predicate");
                if (parts[predicateIndex].IndexOfAny(['[', ']', ',']) >= 0 ||
                    RequirementCatalogueLanguage.NormalizeIdentification(parts[predicateIndex]) != RequirementCatalogueLanguage.NormalizeIdentification(alias)) continue;
                IReadOnlyList<(RequirementAtomFormatArguments Arguments, IReadOnlyList<AuditOperand> Operands)> combinations = [(new(), [])];
                var identities = new List<string>();
                string? failure = null;
                for (var index = 0; index < slots.Count; index++)
                {
                    var slot = slots[index];
                    if (slot.Role == "predicate") continue;
                    if (slot.Role == "quantity")
                    {
                        if (!RequirementOperandSyntax.TryQuantity(parts[index], slot.Optional, out var quantity))
                        { failure = $"invalid or missing canonical nonnegative Int32 quantity: {parts[index]}"; break; }
                        identities.Add(parts[index].Trim());
                        combinations = combinations.Select(combination => (combination.Arguments with { Quantity = quantity }, combination.Operands)).ToArray();
                        continue;
                    }
                    if (!RequirementOperandSyntax.TryValues(parts[index], slot, out var values))
                    { failure = $"invalid or missing {slot.Role} operand/list: {parts[index]}"; break; }
                    identities.Add(string.Join('\u001f', values.Select(RequirementCatalogueLanguage.NormalizeIdentification)));
                    var alternatives = new List<AuditOperand>();
                    foreach (var value in values)
                    {
                        var identity = RequirementCatalogueLanguage.NormalizeIdentification(value);
                        if (slot.Role == "crest" && slot.Optional && parts[index].Length == 0)
                            alternatives.Add(new(slot.Role, null, "none", ""));
                        else if (slot.Role == "difficulty" || slot.Role == "direction")
                        {
                            if (slot.Role == "direction" && slot.Optional && parts[index].Length == 0) alternatives.Add(new(slot.Role, null, "none", ""));
                            else if ((slot.Role == "difficulty" ? Difficulties : Directions).Contains(identity)) alternatives.Add(new(slot.Role, null, identity, value));
                            else { failure = $"invalid {slot.Role}: {value}"; break; }
                        }
                        else
                        {
                            var catalogue = slot.Role switch
                            {
                                "crest" => context.Crests,
                                "method" => context.Methods,
                                "soul" => context.Souls,
                                _ => throw new InvalidOperationException("Unexpected approved typed operand role.")
                            };
                            var matches = catalogue.Where(row => row.Aliases.Any(candidate => RequirementCatalogueLanguage.NormalizeIdentification(candidate) == identity)).ToArray();
                            if (matches.Length != 1) { failure = $"{(matches.Length == 0 ? "unrecognized" : "ambiguous")} {slot.Role}: {value}"; break; }
                            alternatives.Add(new(slot.Role, matches[0].Id, matches[0].OutputValue, value));
                        }
                    }
                    if (failure is not null) break;
                    // Ordered product: each existing prefix combines with every next alternative.
                    // Validate the whole application before formatting any resulting atom.
                    combinations = combinations.SelectMany(combination => alternatives.Select(operand => (slot.Role switch
                    {
                        "difficulty" => combination.Arguments with { Difficulty = operand.Value },
                        "direction" => combination.Arguments with { Direction = operand.Value },
                        "crest" => combination.Arguments with { CrestOutputValue = operand.Value },
                        "method" => combination.Arguments with { MethodOutputValue = operand.Value },
                        "soul" => combination.Arguments with { SoulOutputValue = operand.Value },
                        _ => throw new InvalidOperationException("Unexpected approved operand role.")
                    }, (IReadOnlyList<AuditOperand>)[.. combination.Operands, operand]))).ToArray();
                }
                if (failure is not null) { candidates.Add(new(null, failure)); continue; }
                // Only equivalent complete raw allocations collapse. Entry order/multiplicity remain in the key
                // and in the product; no output atom, list entry or DNF clause is deduplicated.
                if (!interpretations.Add(string.Join('\u001e', identities))) continue;
                try
                {
                    var atoms = combinations.Select(combination => MakeAtom(predicate, combination.Arguments, combination.Operands, null)).ToArray();
                    var grouped = atoms.Aggregate((left, right) => new OrNode(left, right));
                    candidates.Add(new(grouped, null));
                }
                catch (Exception exception) { candidates.Add(new(null, $"predicate '{predicate.Name}' could not format its output: {exception.Message}")); }
            }
        }

        private Node MakeAtom(RoomGraphPredicateDefinition predicate, RequirementAtomFormatArguments arguments, IReadOnlyList<AuditOperand> operands, Guid? dependencyId) =>
            new AtomNode(RequirementAtomFormatter.Format(predicate.Syntax, predicate.OutputSyntax, arguments),
                new(predicate.Id, predicate.OutputSyntax, arguments, operands, dependencyId, atomStart, atomLength));

        private (string? LocationId, PreparedDependencyFailure? Failure, Guid? CheckId) ResolveDependency(string value)
        {
            var operand = value.TrimStart();
            (string?, PreparedDependencyFailure?, Guid?) Fail(PreparedDependencyProblem problem, string cause, Guid? relatedRoom = null) =>
                (null, new(problem, operand, cause, relatedRoom), null);
            if (operand.Length == 0) return Fail(PreparedDependencyProblem.MissingOperand, "required check name is missing");
            var qualifiers = FindQualifiers(operand);
            if (qualifiers.Any(value => value.Word == "GLOBAL")) return Fail(PreparedDependencyProblem.InvalidScope, "GLOBAL is not supported; use THE for full-catalogue scope");
            Guid? targetRoom = owningRoomId;
            string checkName;
            if (qualifiers.Count == 0) checkName = operand;
            else if (qualifiers.Count == 1 && qualifiers[0].Word == "THE" && qualifiers[0].Index == 0)
            {
                targetRoom = null;
                checkName = operand[3..].TrimStart();
            }
            else if (qualifiers.Count == 1 && qualifiers[0].Word == "IN" && qualifiers[0].Index > 0)
            {
                checkName = operand[..qualifiers[0].Index].TrimEnd();
                var roomText = operand[(qualifiers[0].Index + 2)..].TrimStart();
                if (checkName.Length == 0 || roomText.Length == 0) return Fail(PreparedDependencyProblem.InvalidScope, "check dependency has an incomplete IN scope");
                var roomIdentity = RequirementCatalogueLanguage.NormalizeIdentification(roomText);
                var rooms = context.Rooms.Where(room => RequirementCatalogueLanguage.NormalizeIdentification(room.ReferenceId) == roomIdentity).ToArray();
                if (rooms.Length != 1) return rooms.Length == 0 ? Fail(PreparedDependencyProblem.MissingRoom, $"dependency room was not found: {roomText}") : Fail(PreparedDependencyProblem.AmbiguousRoom, $"dependency room is ambiguous: {roomText}");
                targetRoom = rooms[0].Id;
            }
            else return Fail(PreparedDependencyProblem.InvalidScope, "check dependency has invalid or conflicting scope syntax");

            if (string.IsNullOrWhiteSpace(checkName)) return Fail(PreparedDependencyProblem.MissingOperand, "required check name is missing");
            var identity = RequirementCatalogueLanguage.NormalizeIdentification(checkName);
            var checks = context.Checks.Where(check => (targetRoom is null || check.RoomId == targetRoom) &&
                RequirementCatalogueLanguage.NormalizeIdentification(check.FriendlyName) == identity).ToArray();
            if (checks.Length != 1) return checks.Length == 0 ? Fail(PreparedDependencyProblem.MissingCheck, $"dependency check was not found: {checkName}", targetRoom) : Fail(PreparedDependencyProblem.AmbiguousCheck, $"dependency check is ambiguous: {checkName}", targetRoom);
            return checks[0].LocationId is { } id ? (id, null, checks[0].Id) : Fail(PreparedDependencyProblem.InvalidIdentity, $"dependency check has no valid export location identity: {checkName}", checks[0].RoomId);
        }

        private static List<(string Word, int Index)> FindQualifiers(string text)
        {
            var result = new List<(string, int)>();
            for (var index = 0; index < text.Length; index++)
                foreach (var word in new[] { "IN", "THE", "GLOBAL" })
                    if (WordAt(text, word, index)) { result.Add((word, index)); index += word.Length - 1; break; }
            return result;
        }

        private static bool TryLeading(string value, string alias, out string leading)
        {
            var suffix = " " + alias;
            if (value.EndsWith(suffix, StringComparison.Ordinal)) { leading = value[..^suffix.Length]; return leading.Length > 0; }
            leading = string.Empty;
            return false;
        }

        private static bool TryRemainder(string value, string alias, out string remainder)
        {
            var prefix = alias + " ";
            if (value.StartsWith(prefix, StringComparison.Ordinal)) { remainder = value[prefix.Length..]; return true; }
            remainder = string.Empty;
            return false;
        }

        private static int PrefixLength(string text, string alias)
        {
            var target = RequirementCatalogueLanguage.NormalizeIdentification(alias);
            for (var end = 1; end <= text.Length; end++)
                if (RequirementCatalogueLanguage.NormalizeIdentification(text[..end]) == target &&
                    (end == text.Length || char.IsWhiteSpace(text[end]))) return end;
            return -1;
        }

        private bool WordAt(string word) => WordAt(source, word, position);
        private static bool WordAt(string text, string word, int index) => index + word.Length <= text.Length &&
            text.AsSpan(index, word.Length).SequenceEqual(word) && !IsIdentificationRuneBefore(text, index) && !IsIdentificationRuneAt(text, index + word.Length);
        private static bool IsIdentificationRuneBefore(string text, int index) => index > 0 && Rune.DecodeLastFromUtf16(text.AsSpan(0, index), out var rune, out _) == OperationStatus.Done && IsIdentificationRune(rune);
        private static bool IsIdentificationRuneAt(string text, int index) => index < text.Length && Rune.DecodeFromUtf16(text.AsSpan(index), out var rune, out _) == OperationStatus.Done && IsIdentificationRune(rune);
        private static bool IsIdentificationRune(Rune rune) => Rune.IsLetter(rune) || Rune.GetUnicodeCategory(rune) == UnicodeCategory.DecimalDigitNumber;
        private void SkipWhitespace() { while (position < source.Length && char.IsWhiteSpace(source[position])) position++; }
    }
}
