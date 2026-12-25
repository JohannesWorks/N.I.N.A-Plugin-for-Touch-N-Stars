using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using NINA.Core.Enum;
using NINA.Sequencer;
using NINA.Sequencer.Conditions;
using NINA.Sequencer.Container;
using NINA.Sequencer.SequenceItem;
using NINA.Sequencer.Trigger;
using NINA.Sequencer.Interfaces.Mediator;
using static TouchNStars.Server.Controllers.SequenceController;

namespace TouchNStars.Server.V3.Domains;

/// <summary>
/// Reads the <c>sequence</c> topic. NINA reports the start and the end of a sequence, but not what happens in between, so
/// it has to be asked. Only copies of NINA's lists are gone through, which NINA makes under its own lock.
///
/// Ids and revision are those of <c>/api/sequence/current</c>, where a client gets the content.
/// </summary>
internal sealed class SequenceReader(ISequenceMediator sequence, TimeProvider time = null)
{
    private readonly SequenceValues values = new(time ?? TimeProvider.System);
    private string lastRevision;

    public SequenceTopic Read()
    {
        ISequenceRootContainer root = FindMainContainer(sequence);
        if (root == null) return new SequenceTopic();

        EnsureIdScope(root);
        long start = CurrentIdSeq();
        values.NextPass();
        var walk = new Walk(values);
        string rootId = GetOrCreateId(root, ObjectType.Item);
        walk.Seen.Add(root);
        walk.Go(root, rootId, root.Status == SequenceEntityStatus.RUNNING, false);

        string revision = HashStructure(walk.Structure.ToString());
        // An item that is just being moved may be in neither of its two places. It would come back with a new id.
        if (revision == lastRevision) PruneRegistry(walk.Seen, start);
        lastRevision = revision;

        return new SequenceTopic
        {
            // The areas for start, targets and end are always there
            Loaded = walk.Seen.Count > 1 + root.GetItemsSnapshot().OfType<ISequenceContainer>().Count(),
            Running = sequence.IsAdvancedSequenceRunning(),
            Revision = revision,
            TargetCount = walk.TargetCount,
            Target = walk.Target,
            RunningItems = walk.RunningItems,
            ActiveConditions = walk.ActiveConditions,
            Status = walk.Status,
            Values = walk.Values
        };
    }

    private sealed class Walk(SequenceValues reader)
    {
        public readonly HashSet<object> Seen = new(ReferenceEqualityComparer.Instance);
        public readonly StringBuilder Structure = new();
        public readonly List<SequenceEntity> RunningItems = new();
        public readonly List<SequenceEntity> ActiveConditions = new();
        public readonly Dictionary<string, string> Status = new();
        public readonly Dictionary<string, IReadOnlyDictionary<string, object>> Values = new();
        public int TargetCount;
        public SequenceTarget Target;

        public void Go(ISequenceContainer container, string id, bool running, bool insideTarget)
        {
            if (container is SequenceContainer own)
            {
                foreach (ISequenceTrigger trigger in own.GetTriggersSnapshot())
                {
                    SequenceEntityStatus triggerStatus = trigger.Status;
                    string triggerId = Add(trigger, triggerStatus, ObjectType.Trigger, "T", id);
                    if (triggerStatus == SequenceEntityStatus.RUNNING) RunningItems.Add(Entity(trigger, triggerId));
                }
                foreach (ISequenceCondition condition in own.GetConditionsSnapshot())
                {
                    SequenceEntityStatus conditionStatus = condition.Status;
                    string conditionId = Add(condition, conditionStatus, ObjectType.Condition, "C", id);
                    if (running && conditionStatus != SequenceEntityStatus.DISABLED)
                    {
                        ActiveConditions.Add(Entity(condition, conditionId));
                    }
                }
            }

            foreach (ISequenceItem item in container.GetItemsSnapshot())
            {
                // Read once: it may change at any moment, and must be the same everywhere in the topic
                SequenceEntityStatus status = item.Status;
                string itemId = Add(item, status, ObjectType.Item, "I", id);
                bool isTarget = false;
                if (item is IDeepSkyObjectContainer target && !insideTarget)
                {
                    isTarget = true;
                    TargetCount++;
                    if (status == SequenceEntityStatus.RUNNING) Target ??= new SequenceTarget(itemId, NameOf(target), TargetCount);
                }

                int before = RunningItems.Count;
                if (item is ISequenceContainer child) Go(child, itemId, status == SequenceEntityStatus.RUNNING, insideTarget || isTarget);
                // Of a container only what runs in it, unless it is between two items
                if (status == SequenceEntityStatus.RUNNING && RunningItems.Count == before) RunningItems.Add(Entity(item, itemId));
            }
        }

        private string Add(ISequenceEntity entity, SequenceEntityStatus status, ObjectType type, string kind, string parentId)
        {
            string id = GetOrCreateId(entity, type);
            Seen.Add(entity);
            AppendToStructure(Structure, parentId, kind, id);
            if (status != SequenceEntityStatus.CREATED) Status[id] = status.ToString();
            if (reader.Read(entity) is { } found) Values[id] = found;
            return id;
        }

        private static SequenceEntity Entity(ISequenceEntity entity, string id) => new(id, entity.Name ?? "", entity.GetType().FullName);

        private static string NameOf(IDeepSkyObjectContainer container) =>
            container.Target?.TargetName is { } name && !string.IsNullOrWhiteSpace(name) ? name.Trim() : container.Name?.Trim() ?? "";
    }
}
