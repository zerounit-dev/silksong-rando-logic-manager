namespace Silksong_Rando_Logic_Manager.Services;

public sealed partial class SceneDumpParser
{
    private const string SaltsporeType = "Saltspore";
    private const string SaltsporeReferenceShape = "saltspore reference";

    private sealed partial class CheckReview
    {
        private const string SaltsporeReason = "Saltspore actor with its own proximity trigger and journal record.";

        private bool AdmitSaltspore(SceneDumpObject node)
        {
            // Native counts possible competing claims before taking a fact from
            // one proved component. The trigger is that component's own operand,
            // not a scene-wide lookup of a name such as "Hero Range".
            if (node.Classification != SceneDumpClassification.Other || !Has(node, SaltsporeType) ||
                !ownerClaims[node].ReadableSaltsporeOwner ||
                Native(node, SaltsporeType) is not { } owned ||
                owned.Get("journalRecord")?.Reference() is not { Type: "EnemyJournalRecord", Name: SaltsporeType } ||
                owned.Get("heroTrigger")?.Reference() is not { Type: "TrackTriggerObjectsLineOfSight", Name: { } triggerName } ||
                !ReadableIdentity(triggerName) ||
                Has(node, "ActiveCorpse") || Ancestors(node).Any(parent => Has(parent, "ActiveCorpse")) ||
                node.Components.Any(component => component.Type == "HealthManager" && component.RedirectedHealthReceiver))
                return false;

            node.IsEnemyActorCandidate = true;
            node.Classification = SceneDumpClassification.Enemy;
            node.JournalName = SceneClassificationService.ResolveJournalName(node, SaltsporeType);
            return true;
        }
    }
}
