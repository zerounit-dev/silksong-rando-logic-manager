using Microsoft.EntityFrameworkCore;
using Silksong_Rando_Logic_Manager.Data;
using SilksongRandoLogicManager.Contracts;

namespace Silksong_Rando_Logic_Manager.Services;

public sealed partial class RequirementCatalogueService
{
    public Task<RequirementCatalogueCommandOutcome> ApplyAsync(ApplyFishingGroup command, CancellationToken token) =>
        ExecuteAsync(async (db, ct) =>
        {
            var name = command.Name?.Trim();
            if (string.IsNullOrEmpty(name))
                return Invalid("Name", command.Id ?? Guid.Empty, name, "Enter a reelbug group name.");
            var output = command.OutputValue?.Trim();
            if (string.IsNullOrEmpty(output))
                return Invalid("OutputValue", command.Id ?? Guid.Empty, name, "Enter a reelbug group Output Value.");
            var rows = await OrderedFishingGroupsAsync(db, ct);
            var row = rows.Find(x => x.Id == command.Id);
            if (command.Id is not null && row is null)
                return RequirementCatalogueCommandOutcome.Missing("The reelbug group no longer exists.");
            if (rows.Any(x => x != row && FishingGroupText.NameComparer.Equals(x.Name.Trim(), name)))
                return Invalid("Name", command.Id ?? Guid.Empty, name, "A reelbug group already has this name.");
            if (rows.Any(x => x != row && FishingGroupText.NameComparer.Equals(x.OutputValue?.Trim(), output)))
                return Invalid("OutputValue", command.Id ?? Guid.Empty, name, "A reelbug group already has this Output Value.");
            if (row is null)
            {
                row = new FishingGroup { Id = Guid.NewGuid() };
                db.FishingGroups.Add(row);
                rows.Add(row);
            }
            row.Name = name;
            row.OutputValue = output;
            row.Comment = string.IsNullOrWhiteSpace(command.Comment) ? null : command.Comment;
            return await SaveFishingOrderAsync(rows, db, ct);
        }, token, fishingGroups: true);

    public Task<RequirementCatalogueCommandOutcome> DeleteFishingGroupAsync(Guid id, CancellationToken token) =>
        ExecuteAsync(async (db, ct) =>
        {
            var rows = await OrderedFishingGroupsAsync(db, ct);
            var row = rows.Find(x => x.Id == id);
            if (row is null) return RequirementCatalogueCommandOutcome.Missing("The reelbug group no longer exists.");
            db.FishingGroups.Remove(row);
            rows.Remove(row);
            return await SaveFishingOrderAsync(rows, db, ct);
        }, token, fishingGroups: true);

    public Task<RequirementCatalogueCommandOutcome> ReorderFishingGroupAsync(Guid id, int index, CancellationToken token) =>
        ExecuteAsync(async (db, ct) =>
        {
            var rows = await OrderedFishingGroupsAsync(db, ct);
            var row = rows.Find(x => x.Id == id);
            if (row is null) return RequirementCatalogueCommandOutcome.Missing("The reelbug group no longer exists.");
            if (index < 0 || index >= rows.Count)
                return Invalid("TargetIndex", id, row.Name, "Target index is outside the reelbug groups order.");
            rows.Remove(row);
            rows.Insert(index, row);
            return await SaveFishingOrderAsync(rows, db, ct);
        }, token, fishingGroups: true);

    private static Task<List<FishingGroup>> OrderedFishingGroupsAsync(LogicDbContext db, CancellationToken token) =>
        db.FishingGroups.OrderBy(x => x.SortOrder).ThenBy(x => x.Id).ToListAsync(token);

    private static async Task<RequirementCatalogueCommandOutcome> SaveFishingOrderAsync(List<FishingGroup> rows,
        LogicDbContext db, CancellationToken token)
    {
        for (var i = 0; i < rows.Count; i++) rows[i].SortOrder = i;
        await db.SaveChangesAsync(token);
        return RequirementCatalogueCommandOutcome.Committed();
    }
}
