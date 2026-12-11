namespace Silksong_Rando_Logic_Manager.Services;

// Modal review defaults only. Shared classification and operational import never call this policy.
public static class SceneWorkbenchReviewPolicy
{
    public static SceneWorkbenchEnemyEvidence CompareEnemyEvidence(SceneDumpObject node, string requirements, string notes)
    {
        var incomingRequirement = SceneEnemySpawnNotesResolver.EnemyRequirements(node);
        var incomingNotes = SceneEnemySpawnNotesResolver.EnemyNotes(node);
        var incomingWorld = ScenePlacementWorldResolver.AutoRequirementWorld(incomingRequirement);
        var requirementRecorded = EqualField(requirements, incomingRequirement) ||
            incomingWorld != ScenePlacementWorldAvailability.Unknown &&
                requirements.Split('\n').Any(line => ScenePlacementWorldResolver.AutoRequirementWorld(line.Trim()) == incomingWorld);
        var facts = node.SpawnConditions.Select(test => $"{test.Field}={(test.Value ? "true" : "false")}").ToArray();
        var notesRecorded = EqualField(notes, incomingNotes);
        IReadOnlyList<SceneWorkbenchEvidencePiece> pieces;
        if (node.InactiveEnemyReason.Length > 0)
            pieces = [Piece(incomingNotes, notesRecorded, false)];
        else
        {
            // Enumerate captured literal spellings, including opposite values to shield delimiters
            // inside criterion names. This is documentation comparison, not requirement parsing.
            var spellings = node.SpawnConditions.SelectMany(test => new[] { $"{test.Field}=true", $"{test.Field}=false" })
                .Distinct(StringComparer.Ordinal).ToArray();
            var recorded = LiteralClauses(requirements, spellings, false).Concat(LiteralClauses(notes, spellings, true))
                .ToHashSet(StringComparer.Ordinal);
            pieces = facts.Select(fact => Piece(fact, notesRecorded || recorded.Contains(fact), false)).ToArray();
        }
        var status = new List<string>();
        status.AddRange(node.WorkbenchCheckEvidence);
        if (node.ObservedDisablement != SceneEnemyDisablement.None)
        {
            var disabled = node.ObservedDisablement;
            status.Add(disabled switch
            {
                SceneEnemyDisablement.SelfAndAncestor => "Enemy and its parent were disabled.",
                SceneEnemyDisablement.Self => "Enemy was disabled.",
                _ => "Enemy parent was disabled."
            });
            if (disabled != SceneEnemyDisablement.Ancestor && !node.HasDirectActivation)
                status.Add(node.HasUnverifiedInverseActivation
                    ? "A condition restricts the enemy; activation was not verified."
                    : "No activation rule found for the enemy.");
            if (disabled != SceneEnemyDisablement.Self)
            {
                foreach (var test in node.DisabledAncestorWorldActivation)
                    status.Add($"Parent activation condition: {test.Field}={(test.Value ? "true" : "false")}.");
                if (node.PlacementAvailable)
                    foreach (var source in node.AncestorBreakActivationSources)
                        status.Add($"Breaking {source} enables an enemy parent.");
                if (node.HasUnverifiedAncestorInverseActivation)
                    status.Add("A condition restricts an enemy parent; activation was not verified.");
            }
            if (node.PlacementAvailable)
                foreach (var source in node.BreakActivationSources)
                    status.Add($"Breaking {source} enables the enemy.");
        }
        var fsmSection = SceneEnemySpawnNotesResolver.FsmNotes(node);
        if (node.HasGoverningConditions) status.Add("Conditions found.");
        if (fsmSection.Length > 0) status.Add("FSM Boolean flags were read; their names alone do not prove which conditions control this enemy.");
        if (node.HasPersistenceContext) status.Add("Saved-state flags were found; their captured values do not prove this placement is invalid or which conditions control it.");
        if (node.HasIncompleteConditionEvidence) status.Add("Some conditions could not be read.");
        if (node.HasIncompletePersistenceEvidence) status.Add("Some saved-state flag contents could not be read.");
        if (!node.HasGoverningConditions && !node.HasIncompleteConditionEvidence && node.FsmBooleanNames.Count == 0 &&
            !node.HasPersistenceContext && !node.HasIncompletePersistenceEvidence && !node.HasDirectActivation &&
            node.DisabledAncestorWorldActivation.Count == 0 && node.AncestorBreakActivationSources.Count == 0)
            status.Add("No conditions were found in the available evidence.");
        status.Add("Missing or undisplayed evidence does not mean there are no conditions.");
        var fsmRecorded = notesRecorded || fsmSection.Length > 0 && notes.Split('\n').Any(line => line.Trim() == fsmSection.Trim());
        var fsmPiece = new SceneWorkbenchEvidencePiece(fsmSection, fsmRecorded,
            fsmRecorded ? "The complete generated FSM Boolean flags section was found as exact text in your Notes."
                : "The complete generated FSM Boolean flags section was not found as exact text in your Notes. This does not mean the conditions are absent or prove which conditions control this enemy.");
        return new(Piece(incomingRequirement, requirementRecorded, true), pieces,
            node.InactiveEnemyReason.Length == 0 && facts.Length > 0, string.Join(' ', status),
            node.HasIncompleteConditionEvidence || node.HasIncompletePersistenceEvidence, fsmPiece);
    }

    private static bool EqualField(string authored, string incoming) => incoming.Length > 0 && authored.Trim() == incoming.Trim();
    private static SceneWorkbenchEvidencePiece Piece(string text, bool recorded, bool requirement) => new(text, recorded,
        recorded ? "Already recorded" : requirement ? "This exact text was not found in your Requirements. This does not mean the condition is absent."
            : "This exact text was not found in your Requirements or Notes. This does not mean the condition is absent.");

    private static IEnumerable<string> LiteralClauses(string authored, IReadOnlyList<string> spellings, bool allowPrefix)
    {
        var matches = new List<(int Start, int End, string Text)>();
        for (var boundary = 0; boundary <= authored.Length; boundary++)
        {
            if (boundary > 0 && !Delimiter(authored[boundary - 1])) continue;
            var start = boundary;
            while (start < authored.Length && char.IsWhiteSpace(authored[start])) start++;
            const string prefix = "Spawn conditions:";
            if (allowPrefix && authored.AsSpan(start).StartsWith(prefix, StringComparison.Ordinal))
            {
                start += prefix.Length;
                while (start < authored.Length && char.IsWhiteSpace(authored[start])) start++;
            }
            foreach (var spelling in spellings)
            {
                if (!authored.AsSpan(start).StartsWith(spelling, StringComparison.Ordinal)) continue;
                var end = start + spelling.Length;
                var tail = end;
                while (tail < authored.Length && char.IsWhiteSpace(authored[tail]) && !Delimiter(authored[tail])) tail++;
                if (tail == authored.Length || Delimiter(authored[tail])) matches.Add((start, end, spelling));
            }
        }
        // A comma/newline/semicolon embedded in a known literal name is not a new fact.
        return matches.Where(match => !matches.Any(outer => outer.Start <= match.Start && outer.End >= match.End &&
            (outer.Start < match.Start || outer.End > match.End)))
            .Select(match => match.Text);
    }

    private static bool Delimiter(char value) => value is '\n' or '\r' or ';' or ',';
}

public sealed record SceneWorkbenchEvidencePiece(string Text, bool AlreadyRecorded, string Explanation);
public sealed record SceneWorkbenchEnemyEvidence(SceneWorkbenchEvidencePiece Requirement, IReadOnlyList<SceneWorkbenchEvidencePiece> Notes,
    bool HasFiniteFacts, string StatusExplanation, bool Incomplete, SceneWorkbenchEvidencePiece FsmSection);
