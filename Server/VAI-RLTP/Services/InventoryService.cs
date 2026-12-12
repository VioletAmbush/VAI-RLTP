using System.Globalization;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Extensions;
using SPTarkov.Server.Core.Helpers.Items;
using SPTarkov.Server.Core.Helpers.Profile;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Inventory;
using SPTarkov.Server.Core.Models.Eft.ItemEvent;
using SPTarkov.Server.Core.Models.Spt.Config;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Services.Commerce;
using SPTarkov.Server.Core.Services.Locales;
using SPTarkov.Server.Core.Utils;
using SPTarkov.Server.Core.Utils.Cloners;
using To = SPTarkov.Server.Core.Models.Eft.Inventory.To;

namespace VAI.RLTP.Services;

[Injectable(InjectionType.Singleton)]
public sealed class InventoryService
{
    private readonly InventoryPlacement _inventory;
    private readonly ItemHelper _items;
    private readonly TemplateTable _templates;
    private readonly ICloner _cloner;
    private readonly Func<MongoId, string> _itemName;
    private readonly Action<MongoId, string, List<Item>?> _sendMessage;

    public InventoryService(ISptLogger<InventoryHelper> logger, HttpResponseUtil httpResponse,
        DialogueHelper dialogue, ProfileHelper profiles, ItemHelper items,
        ServerLocalisationService serverLocale, InventoryConfig config, ICloner cloner,
        TemplateTable templates, LocaleService locales, MailSendService mail)
        : this(new InventoryPlacement(logger, httpResponse, dialogue, profiles, items, serverLocale, config, cloner),
            items, templates, cloner,
            tpl =>
            {
                var name = locales.GetLocaleDb(locales.GetDesiredGameLocale()).GetValueOrDefault($"{tpl} Name");
                return string.IsNullOrWhiteSpace(name) ? templates.Items[tpl].Name ?? tpl.ToString() : name;
            },
            (session, message, attachments) => mail.SendSystemMessageToPlayer(session, message, attachments))
    { }

    internal InventoryService(InventoryPlacement inventory, ItemHelper items, TemplateTable templates,
        ICloner cloner, Func<MongoId, string> itemName, Action<MongoId, string, List<Item>?> sendMessage)
    {
        _inventory = inventory;
        _items = items;
        _templates = templates;
        _cloner = cloner;
        _itemName = itemName;
        _sendMessage = sendMessage;
    }

    public int GrantRewards(PmcData profile, MongoId sessionId, List<Item> rewards)
    {
        if (rewards.Count == 0)
        {
            return 0;
        }
        var trees = PrepareItems(rewards);
        var stash = _inventory.StashMap(profile);
        var sorting = _inventory.SortingMap(profile);
        var lost = new List<Item>();
        var delivered = 0;
        foreach (var tree in trees)
        {
            // The SPT batch helper preflights only the stash. Check both maps and
            // use its single-tree API so a full stash can spill onto the sorting table.
            if (!_inventory.CanPlaceItemInContainer(stash, tree)
                && !_inventory.CanPlaceItemInContainer(sorting, tree))
            {
                lost.AddRange(tree);
                continue;
            }

            AddTree(profile, sessionId, tree.ReplaceIDs().ToList());
            delivered++;
        }

        if (lost.Count > 0)
        {
            var lines = lost.GroupBy(item => item.Template)
                .Select(group => $"- {_itemName(group.Key)} x{group.Sum(item => item.Upd?.StackObjectsCount ?? 1).ToString("0.##", CultureInfo.InvariantCulture)}");
            _sendMessage(sessionId,
                "Some rewards did not fit in your stash or sorting table and were lost:\n\n" + string.Join("\n", lines), null);
        }

        return delivered;
    }

    public void AddTemplateItems(PmcData profile, List<Item> configuredItems)
    {
        var stash = _inventory.StashMap(profile);
        var sorting = _inventory.SortingMap(profile);
        foreach (var tree in PrepareItems(configuredItems))
        {
            if (tree[0].ParentId != profile.Inventory!.Stash.ToString())
            {
                // Equipment slots and structural roots are template data, not stash grants.
                profile.Inventory!.Items!.AddRange(tree);
                continue;
            }

            if (!_inventory.CanPlaceItemInContainer(stash, tree)
                && !_inventory.CanPlaceItemInContainer(sorting, tree))
            {
                throw new InvalidOperationException($"RLTP profile template cannot fit item {tree[0].Template}.");
            }

            // AddItemToStash operates on the supplied profile; no live session is looked up.
            AddTree(profile, profile.Id ?? MongoId.Empty(), tree);
        }
    }

    internal List<List<Item>> PrepareItems(List<Item> source)
    {
        var items = _cloner.Clone(source)!;
        foreach (var item in items)
        {
            if (!_templates.Items.TryGetValue(item.Template, out var template)
                || template.Properties?.StackMaxSize is not > 0)
            {
                throw new InvalidOperationException($"RLTP reward has an invalid item template: {item.Template}.");
            }

            var defaults = _items.GenerateUpdForItem(template) ?? new Upd();
            item.Upd ??= new Upd();
            item.Upd.Repairable ??= defaults.Repairable;
            item.Upd.Togglable ??= defaults.Togglable;
            item.Upd.Foldable ??= defaults.Foldable;
            item.Upd.FireMode ??= defaults.FireMode;
            item.Upd.MedKit ??= defaults.MedKit;
            item.Upd.FoodDrink ??= defaults.FoodDrink;
            item.Upd.Light ??= defaults.Light;
            item.Upd.StackObjectsCount ??= 1;
        }

        var ids = items.Select(item => item.Id.ToString()).ToHashSet();
        var result = new List<List<Item>>();
        foreach (var root in items.Where(item => item.ParentId is null || !ids.Contains(item.ParentId)))
        {
            var tree = items.GetItemWithChildren(root.Id);
            if (tree.Count == 1)
            {
                result.AddRange(_items.SplitStackIntoSeparateItems(root));
            }
            else
            {
                result.Add(tree);
            }
        }

        return result;
    }

    private void AddTree(PmcData profile, MongoId sessionId, List<Item> tree)
    {
        var output = CreateOutput(sessionId);
        _inventory.AddItemToStash(sessionId, new AddItemDirectRequest
        {
            ItemWithModsToAdd = tree,
            FoundInRaid = tree[0].Upd?.SpawnedInSession ?? false,
            UseSortingTable = true
        }, profile, output);
        if (output.Warnings!.Count > 0 || output.ProfileChanges[sessionId].Items!.NewItems!.Count != tree.Count)
        {
            throw new InvalidOperationException("SPT could not add RLTP items: "
                + string.Join("; ", output.Warnings.Select(warning => warning.ErrorMessage)));
        }
    }

    public void RetainItems(PmcData profile, HashSet<string> retainedIds, MongoId? sessionId = null)
    {
        var retained = profile.Inventory!.Items!.Where(item => retainedIds.Contains(item.Id.ToString())).ToList();
        var displaced = retained.Where(item => !string.IsNullOrEmpty(item.ParentId)
            && !retainedIds.Contains(item.ParentId)).ToList();
        Relocate(profile, retained, displaced, sessionId);
        RemoveTrees(profile, profile.Inventory!.Items!.Where(item => !retainedIds.Contains(item.Id.ToString()))
            .Select(item => item.Id).ToHashSet(), sessionId);
    }

    public void RemoveTrees(PmcData profile, HashSet<MongoId> ids, MongoId? sessionId = null)
    {
        var roots = profile.Inventory!.Items!.Where(item => ids.Contains(item.Id)
            && (string.IsNullOrEmpty(item.ParentId) || !MongoId.IsValidMongoId(item.ParentId) || !ids.Contains(new MongoId(item.ParentId))))
            .Select(item => item.Id).ToList();
        foreach (var root in roots)
        {
            _inventory.RemoveItem(profile, root, sessionId ?? MongoId.Empty());
        }
        ClearMissingBindings(profile);
    }

    public bool RepairMissingLocations(PmcData profile, MongoId? sessionId = null)
    {
        var inventory = profile.Inventory!;
        var missing = inventory.Items!.Where(item => item.Location is null
            && (item.ParentId == inventory.Stash.ToString() || item.ParentId == inventory.SortingTable.ToString())).ToList();
        if (missing.Count == 0)
        {
            return false;
        }

        Relocate(profile, inventory.Items!, missing, sessionId);
        return true;
    }

    private void Relocate(PmcData profile, List<Item> survivingItems, List<Item> roots, MongoId? sessionId)
    {
        if (roots.Count == 0)
        {
            return;
        }

        var trees = roots.Select(root => survivingItems.GetItemWithChildren(root.Id)).ToList();
        var relocatingIds = trees.SelectMany(tree => tree).Select(item => item.Id).ToHashSet();
        var placementProfile = profile with
        {
            Inventory = profile.Inventory! with
            {
                Items = survivingItems.Where(item => !relocatingIds.Contains(item.Id)).ToList()
            }
        };
        var stash = _inventory.StashMap(placementProfile);
        var sorting = _inventory.SortingMap(placementProfile);
        var moves = new List<Item>();
        var recovery = new List<Item>();
        var recoveryRoots = new HashSet<MongoId>();
        foreach (var tree in trees)
        {
            var copy = _cloner.Clone(tree)!;
            if (_inventory.PlaceItemInContainer(stash, copy, profile.Inventory!.Stash.ToString()!).Success == true
                || _inventory.PlaceItemInContainer(sorting, copy, profile.Inventory!.SortingTable.ToString()!).Success == true)
            {
                moves.Add(copy[0]);
            }
            else
            {
                if (sessionId is null)
                {
                    throw new InvalidOperationException($"RLTP profile template cannot relocate item {tree[0].Template}.");
                }
                copy[0].ParentId = null;
                copy[0].SlotId = null;
                copy[0].Location = null;
                recovery.AddRange(copy);
                recoveryRoots.Add(tree[0].Id);
            }
        }

        // Move retained descendants before removing any disposable ancestors.
        foreach (var item in moves)
        {
            if (!_inventory.MoveItemInternal(profile, profile.Inventory!.Items!, new InventoryMoveRequestData
            {
                Action = "Move",
                Item = item.Id,
                To = new To { Id = item.ParentId, Container = item.SlotId, Location = item.Location }
            }, out var error))
            {
                throw new InvalidOperationException($"SPT could not relocate RLTP item {item.Id}: {error}");
            }
        }

        if (recovery.Count > 0)
        {
            // SPT regenerates attachment IDs in mail; in-inventory relocations keep their IDs.
            _sendMessage(sessionId!.Value,
                "These protected items could not fit in your stash or sorting table and have been returned to you.", recovery);
            RemoveTrees(profile, recoveryRoots, sessionId);
        }
    }

    private static void ClearMissingBindings(PmcData profile)
    {
        var inventory = profile.Inventory!;
        var ids = inventory.Items!.Select(item => item.Id).ToHashSet();
        if (inventory.FastPanel is null)
        {
            return;
        }
        foreach (var key in inventory.FastPanel.Keys.Where(key => !ids.Contains(inventory.FastPanel[key])).ToList())
        {
            inventory.FastPanel.Remove(key);
        }
    }

    internal static ItemEventRouterResponse CreateOutput(MongoId sessionId) => new()
    {
        Warnings = [],
        ProfileChanges = new Dictionary<MongoId, ProfileChange>
        {
            [sessionId] = new() { Items = new ItemChanges { NewItems = [], ChangedItems = [], DeletedItems = [] } }
        }
    };
}

// Expose SPT's protected grid builders locally without replacing its DI registration.
internal sealed class InventoryPlacement(ISptLogger<InventoryHelper> logger, HttpResponseUtil httpResponse,
    DialogueHelper dialogue, ProfileHelper profiles, ItemHelper items, ServerLocalisationService locale,
    InventoryConfig config, ICloner cloner)
    : InventoryHelper(logger, httpResponse, dialogue, profiles, items, locale, config, cloner)
{
    internal int[,] StashMap(PmcData profile) => GetStashSlotMap(profile);
    internal int[,] SortingMap(PmcData profile) => GetSortingTableSlotMap(profile);
}
