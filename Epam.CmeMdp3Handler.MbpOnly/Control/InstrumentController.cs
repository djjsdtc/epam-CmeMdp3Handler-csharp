using Epam.CmeMdp3Handler.Channel;
using Epam.CmeMdp3Handler.Core.Channel;
using Epam.CmeMdp3Handler.Sbe.Message;
using Microsoft.Extensions.Logging;
using static Epam.CmeMdp3Handler.Control.IncrementalRefreshQueue;
using static Epam.CmeMdp3Handler.MktData.MdConstants;

namespace Epam.CmeMdp3Handler.Control
{
    public class InstrumentController
    {
        public const int DefQueueSlotInitBufferSize = 50;
        public const int DefIncrQueueSize = 1000;
        public const int DefGapThreshold = 5;

        private static readonly ILogger Logger =
            LoggerFactory.Create(b => b.AddConsole()).CreateLogger<InstrumentController>();

        private readonly int _securityId;
        private string? _secDesc;
        private readonly ChannelContext _channelContext;
        private InstrumentState _state = InstrumentState.INITIAL;
        private long _processedRptSeqNum = 0;
        private InstrumentMdHandler _mdHandler;
        private readonly int _gapThreshold;
        private bool _pendingFullRefresh;
        private readonly IncrementalRefreshQueue _incrRefreshQueue;
        private readonly IncrementalRefreshQueueEntry _incrQueueEntry = new(SbeGroupEntry.Instance());

        public InstrumentController(ChannelContext channelContext, int securityId, string? secDesc,
            int subscriptionFlags, byte maxDepth, int gapThreshold)
        {
            _channelContext = channelContext;
            _securityId = securityId;
            _secDesc = secDesc;
            _gapThreshold = gapThreshold;
            _mdHandler = new InstrumentMdHandler(channelContext, securityId, subscriptionFlags, maxDepth);
            _incrRefreshQueue = new IncrementalRefreshQueue(channelContext.GetIncrQueueSize(),
                channelContext.GetQueueSlotInitBufferSize());
            _channelContext.SubscribeToSnapshotsForInstrument(_securityId);
            _channelContext.NotifyInstrumentStateListeners(_securityId, _secDesc, InstrumentState.NEW, InstrumentState.INITIAL);
        }

        public int GetSubscriptionFlags() => _mdHandler.GetSubscriptionFlags();
        public void SetSubscriptionFlags(int subscrFlags) => _mdHandler.SetSubscriptionFlags(subscrFlags);
        public void AddSubscriptionFlag(int subscriptionFlags) => _mdHandler.AddSubscriptionFlag(subscriptionFlags);
        public void RemoveSubscriptionFlag(int subscriptionFlags) => _mdHandler.RemoveSubscriptionFlag(subscriptionFlags);
        public void SetSecDesc(string secDesc) => _secDesc = secDesc;

        public void Discontinue()
        {
            SwitchState(_state, InstrumentState.DISCONTINUED);
            _mdHandler.SetSubscriptionFlags(MdEventFlags.NOTHING);
            _processedRptSeqNum = 0;
            _pendingFullRefresh = false;
            _incrRefreshQueue.Clear();
            _mdHandler.Reset();
        }

        public bool OnResubscribe(int subscriptionFlags)
        {
            if (_state == InstrumentState.DISCONTINUED)
            {
                SetSubscriptionFlags(subscriptionFlags);
                SwitchState(InstrumentState.DISCONTINUED, InstrumentState.INITIAL);
                return true;
            }
            return false;
        }

        public void OnChannelReset()
        {
            _pendingFullRefresh = false;
            _processedRptSeqNum = 0;
            _incrRefreshQueue.Clear();
            if (_state != InstrumentState.DISCONTINUED)
                SwitchState(_state, InstrumentState.SYNC);
            _mdHandler.Reset();
        }

        private void ReplayContiguousEntries()
        {
            // A late packet can close one gap while another is still outstanding.
            // Keep the valid prefix and the snapshot subscription until fully caught up.
            while (_processedRptSeqNum < _incrRefreshQueue.GetLastRptSeqNum())
            {
                if (_incrRefreshQueue.Poll(_processedRptSeqNum + 1, _incrQueueEntry) == 0)
                {
                    if (_state == InstrumentState.INITIAL || (_pendingFullRefresh && _state == InstrumentState.SYNC))
                        SwitchState(_state, InstrumentState.OUTOFSYNC);
                    return;
                }
                HandleIncrementalRefreshEntry(_incrQueueEntry.IncrPcktSeqNum, _incrQueueEntry.SendingTime,
                    _incrQueueEntry.MatchEventIndicator, _incrQueueEntry.GroupEntry);
                _processedRptSeqNum++;
            }

            if (_state != InstrumentState.SYNC)
                SwitchState(_state, InstrumentState.SYNC);
            if (_pendingFullRefresh)
            {
                _pendingFullRefresh = false;
                _mdHandler.PublishFullRefresh();
            }
        }

        private void SwitchState(InstrumentState prevState, InstrumentState newState)
        {
            _state = newState;
            if (newState == InstrumentState.OUTOFSYNC || newState == InstrumentState.INITIAL)
                _channelContext.SubscribeToSnapshotsForInstrument(_securityId);
            else if (newState == InstrumentState.SYNC || newState == InstrumentState.DISCONTINUED)
                _channelContext.UnsubscribeToSnapshotsForInstrument(_securityId);
            _channelContext.NotifyInstrumentStateListeners(_securityId, _secDesc, prevState, newState);
        }

        private void HandleIncrementalRefreshEntry(long msgSeqNum, long sendingTime, short matchEventIndicator, IFieldSet incrRefreshEntry)
        {
            _channelContext.NotifyIncrementalRefreshListeners(matchEventIndicator, _securityId, _secDesc, msgSeqNum, incrRefreshEntry);
            _mdHandler.HandleIncrementalRefreshEntry(sendingTime, incrRefreshEntry);
        }

        internal void CommitEvent()
        {
            if (_state == InstrumentState.SYNC && _processedRptSeqNum >= _incrRefreshQueue.GetLastRptSeqNum())
                _mdHandler.CommitEvent();
        }

        public int GetSecurityId() => _securityId;

        internal void OnSnapshotFullRefresh(MdpFeedContext feedContext, IMdpMessage fullRefreshMsg, long sendingTime)
        {
            if (_state == InstrumentState.DISCONTINUED || !fullRefreshMsg.HasField(RptSeqNum)) return;
            long snapshotSeq = fullRefreshMsg.GetUInt32(RptSeqNum);
            if (_state != InstrumentState.INITIAL && snapshotSeq <= _processedRptSeqNum) return;

            _channelContext.NotifySnapshotFullRefreshListeners(_secDesc, fullRefreshMsg);
            // Decode into a separate book so a failed snapshot cannot destroy the valid prefix.
            var replacement = new InstrumentMdHandler(_channelContext, _securityId, GetSubscriptionFlags(), _mdHandler.GetMaxDepth());
            replacement.ApplySnapshot(feedContext, fullRefreshMsg, sendingTime);
            _mdHandler = replacement;
            _processedRptSeqNum = snapshotSeq;
            _pendingFullRefresh = true;
            ReplayContiguousEntries();
        }

        internal void OnIncrementalRefresh(MdpFeedContext feedContext, long msgSeqNum,
            short matchEventIndicator, IMdpGroupEntry incrRefreshEntry, long sendingTime)
        {
            if (_state == InstrumentState.DISCONTINUED || !incrRefreshEntry.HasField(RptSeqNum)) return;
            long rptSeqNum = incrRefreshEntry.GetUInt32(RptSeqNum);
            long expected = _processedRptSeqNum + 1;
            if (rptSeqNum < expected) return; // Duplicate from the other feed or covered by a snapshot.
            if (rptSeqNum == expected)
            {
                HandleIncrementalRefreshEntry(msgSeqNum, sendingTime, matchEventIndicator, incrRefreshEntry);
                _processedRptSeqNum = rptSeqNum;
                ReplayContiguousEntries();
                return;
            }

            // Copy the feed's reusable entry into the ring; never rebind it during replay.
            _incrRefreshQueue.Push(rptSeqNum, incrRefreshEntry, msgSeqNum, matchEventIndicator, sendingTime);
            if (_state == InstrumentState.SYNC && rptSeqNum - expected > _gapThreshold)
            {
                Logger.LogWarning(
                    "MDP gap: channel={Channel} feed={Feed} security={SecurityId} symbol={Symbol} packet={Packet} expectedRptSeq={Expected} receivedRptSeq={Received}",
                    _channelContext.GetChannel().GetId(), feedContext.Feed, _securityId, _secDesc, msgSeqNum, expected, rptSeqNum);
                SwitchState(_state, InstrumentState.OUTOFSYNC);
            }
        }
    }
}
