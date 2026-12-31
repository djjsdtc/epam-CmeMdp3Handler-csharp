/*
 * Copyright 2004-2016 EPAM Systems
 * This file is part of Java Market Data Handler for CME Market Data (MDP 3.0).
 * Java Market Data Handler for CME Market Data (MDP 3.0) is free software: you can redistribute it and/or modify it under the terms of the
 * GNU General Public License as published by the Free Software Foundation, either version 3 of the License, or (at your option) any later version.
 * Java Market Data Handler for CME Market Data (MDP 3.0) is distributed in the hope that it will be useful, but WITHOUT ANY WARRANTY;
 * without even the implied warranty of MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.
 * See the GNU General Public License for more details.
 * You should have received a copy of the GNU General Public License along with Java Market Data Handler for CME Market Data (MDP 3.0).
 * If not, see <http://www.gnu.org/licenses/>.
 */

using System;
using System.Collections.Generic;
using System.Threading;
using Epam.CmeMdp3Handler.Core.Channel;
using Epam.CmeMdp3Handler.Core.Channel.Tcp;
using Epam.CmeMdp3Handler.Sbe.Schema;
using Microsoft.Extensions.Logging;

namespace Epam.CmeMdp3Handler.MbpWithMbo.Control
{
    /// <summary>
    /// Detects and recovers from sequence-number gaps using either snapshot recovery or
    /// TCP replay.
    ///
    /// Java: com.epam.cme.mdp3.control.GapChannelController
    /// C# note: Java ReentrantLock -> C# lock statement.
    ///          Java ScheduledExecutorService.execute() -> ThreadPool.QueueUserWorkItem().
    ///          Java Consumer&lt;MdpMessage&gt; (implements) -> Action&lt;IMdpMessage&gt; via Accept() method.
    /// </summary>
    public class GapChannelController : IMdpChannelController
    {
        private static readonly ILogger Log =
            LoggerFactory.Create(b => b.AddConsole()).CreateLogger<GapChannelController>();

        public const int MaxNumberOfTcpAttempts = 3;

        private readonly object _lock = new object();
        private readonly int _gapThreshold;
        private readonly int _maxNumberOfTcpAttempts;
        private readonly IMdpOffHeapBuffer _buffer;
        private readonly ISnapshotRecoveryManager _snapshotRecoveryManager;
        private readonly IChannelController _target;
        private readonly string _channelId;
        private readonly ISnapshotCycleHandler _mboCycleHandler;
        private readonly ISnapshotCycleHandler _mbpCycleHandler;
        private long _lastProcessedSeqNum;
        private bool _wasChannelResetInPrcdPacket;
        private volatile ChannelState _currentState = ChannelState.INITIAL;
        private readonly MdpMessageTypes _mdpMessageTypes;
        private bool _receivingCycle = false;
        private readonly IList<IChannelListener> _channelListeners;
        private readonly ITcpMessageRequester? _tcpMessageRequester;
        private readonly MdpFeedContext _replayContext = new(Feed.A, FeedType.I);
        private bool _tcpPending;
        private int _numberOfTcpAttempts;
        private long _packetsInBufferDuringInitialOrOutOfSync = 0;
        private readonly IList<int> _mboIncrementMessageTemplateIds;
        private readonly IList<int> _mboSnapshotMessageTemplateIds;

        public GapChannelController(IList<IChannelListener> channelListeners, IChannelController target,
            ISnapshotRecoveryManager snapshotRecoveryManager, IMdpOffHeapBuffer buffer, int gapThreshold,
            int maxNumberOfTcpAttempts, string channelId, MdpMessageTypes mdpMessageTypes,
            ISnapshotCycleHandler mboCycleHandler, ISnapshotCycleHandler mbpCycleHandler,
            ITcpMessageRequester? tcpMessageRequester,
            IList<int>? mboIncrementMessageTemplateIds, IList<int>? mboSnapshotMessageTemplateIds)
        {
            _channelListeners = channelListeners;
            _buffer = buffer;
            _snapshotRecoveryManager = snapshotRecoveryManager;
            _target = target;
            _gapThreshold = gapThreshold;
            _maxNumberOfTcpAttempts = maxNumberOfTcpAttempts;
            _channelId = channelId;
            _mdpMessageTypes = mdpMessageTypes;
            _mboCycleHandler = mboCycleHandler;
            _mbpCycleHandler = mbpCycleHandler;
            _tcpMessageRequester = tcpMessageRequester;
            _mboIncrementMessageTemplateIds = mboIncrementMessageTemplateIds ?? new[] { IMdpChannelController.MboIncrementMessageTemplateId43, IMdpChannelController.MboIncrementMessageTemplateId47 };
            _mboSnapshotMessageTemplateIds = mboSnapshotMessageTemplateIds ?? new[] { IMdpChannelController.MboSnapshotMessageTemplateId44, IMdpChannelController.MboSnapshotMessageTemplateId53 };
        }

        public IList<int> GetMboIncrementMessageTemplateIds() => _mboIncrementMessageTemplateIds;

        public IList<int> GetMboSnapshotMessageTemplateIds() => _mboSnapshotMessageTemplateIds;

        public void HandleSnapshotPacket(MdpFeedContext feedContext, MdpPacket mdpPacket)
        {
            long pkgSequence = mdpPacket.GetMsgSeqNum();
            if (Log.IsEnabled(LogLevel.Trace))
            {
                Log.LogTrace("Feed {FeedType}:{Feed} | HandleSnapshotPacket: previous processed sequence '{Prev}', current packet's sequence '{Curr}'",
                    feedContext.FeedType, feedContext.Feed, _lastProcessedSeqNum, pkgSequence);
            }
            lock (_lock)
            {
                if (_currentState == ChannelState.SYNC)
                {
                    _snapshotRecoveryManager.StopRecovery();
                    return;
                }
                if (_currentState is not (ChannelState.INITIAL or ChannelState.OUTOFSYNC) || _tcpPending) return;
                if (pkgSequence == 1)
                {
                    if (_receivingCycle && TryCompleteSnapshot()) return;
                    // Never fill missing reports or chunks with data from another cycle.
                    _mboCycleHandler.Reset();
                    if (_mbpCycleHandler != _mboCycleHandler) _mbpCycleHandler.Reset();
                    _receivingCycle = true;
                }
                if (!_receivingCycle) return;

                // Mark the cycle valid only after decoding and dispatch both succeed.
                _receivingCycle = false;
                foreach (IMdpMessage mdpMessage in mdpPacket)
                {
                    ((IMdpChannelController)this).UpdateSemanticMsgType(_mdpMessageTypes, mdpMessage);
                    if (!IMdpChannelController.IsRecoverySnapshot(mdpMessage)) continue;
                    long lastProcessed = mdpMessage.GetUInt32(MdConstants.LAST_MSG_SEQ_NUM_PROCESSED);
                    int securityId = mdpMessage.GetInt32(MdConstants.SECURITY_ID);
                    long reports = mdpMessage.GetUInt32(MdConstants.TOT_NUM_REPORTS);
                    bool mbo = ((IMdpChannelController)this).IsMboSnapshot(mdpMessage);
                    long chunks = mbo ? mdpMessage.GetUInt32(MdConstants.NO_CHUNKS) : 1;
                    long chunk = mbo ? mdpMessage.GetUInt32(MdConstants.CURRENT_CHUNK) : 1;
                    if (chunk < 1 || chunk > chunks || chunks > int.MaxValue || reports < 1 || reports > int.MaxValue)
                    {
                        Log.LogWarning("Invalid snapshot dimensions for {SecurityId}: {Chunk}/{Chunks}, reports={Reports}", securityId, chunk, chunks, reports);
                        return;
                    }
                    (mbo ? _mboCycleHandler : _mbpCycleHandler).Update(reports, lastProcessed, securityId, chunks, chunk);
                }
                _target.HandleSnapshotPacket(feedContext, mdpPacket);
                _receivingCycle = true;
            }
        }

        private bool TryCompleteSnapshot()
        {
            long low = _mboCycleHandler.GetSmallestSnapshotSequence();
            long high = _mboCycleHandler.GetHighestSnapshotSequence();
            if (low == ISnapshotCycleHandler.SnapshotSequenceUndefined || high < _lastProcessedSeqNum) return false;
            if (_mbpCycleHandler != _mboCycleHandler &&
                (_mbpCycleHandler.GetSmallestSnapshotSequence() != low || _mbpCycleHandler.GetHighestSnapshotSequence() != high))
            {
                Log.LogWarning("Channel {Channel}: MBP/MBO snapshot ranges do not match; waiting for another cycle", _channelId);
                return false;
            }
            // A snapshot is usable only if all buffered packets after its cutoff can be replayed.
            if (!HasContiguousTail(high)) return false;
            _receivingCycle = false;
            _lastProcessedSeqNum = high;
            ProcessMessagesFromBuffer(_replayContext);
            _snapshotRecoveryManager.StopRecovery();
            Log.LogInformation("Channel {Channel}: recovered after buffering {Count} packets", _channelId, _packetsInBufferDuringInitialOrOutOfSync);
            FinishRecovery();
            return true;
        }

        public void HandleIncrementalPacket(MdpFeedContext feedContext, MdpPacket mdpPacket)
        {
            long pkgSequence = mdpPacket.GetMsgSeqNum();
            if (Log.IsEnabled(LogLevel.Trace))
            {
                Log.LogTrace("Feed {FeedType}:{Feed} | HandleIncrementalPacket: previous processed sequence '{Prev}', current packet's sequence '{Curr}'",
                    feedContext.FeedType, feedContext.Feed, _lastProcessedSeqNum, pkgSequence);
            }
            lock (_lock)
            {
                switch (_currentState)
                {
                    case ChannelState.SYNC:
                        long expectedSequence = _lastProcessedSeqNum + 1;
                        if (pkgSequence == expectedSequence)
                        {
                            _target.HandleIncrementalPacket(feedContext, mdpPacket);
                            if (_wasChannelResetInPrcdPacket)
                            {
                                _wasChannelResetInPrcdPacket = false;
                            }
                            else
                            {
                                _lastProcessedSeqNum = pkgSequence;
                            }
                            ProcessMessagesFromBuffer(feedContext);
                        }
                        else if (pkgSequence > expectedSequence)
                        {
                            _buffer.Add(pkgSequence, mdpPacket);
                            if (pkgSequence > (expectedSequence + _gapThreshold))
                            {
                                if (Log.IsEnabled(LogLevel.Information))
                                {
                                    Log.LogInformation("Past gap of {GapThreshold} expected {Expected} current {Current}, lost count {Lost}",
                                        _gapThreshold, expectedSequence, pkgSequence, pkgSequence - expectedSequence);
                                }
                                SwitchState(ChannelState.OUTOFSYNC);
                                long amountOfLostMessages = pkgSequence - expectedSequence;
                                if (_numberOfTcpAttempts < _maxNumberOfTcpAttempts
                                    && amountOfLostMessages <= ITcpMessageRequester.MaxAvailableMessages
                                    && _tcpMessageRequester != null)
                                {
                                    if (Log.IsEnabled(LogLevel.Trace))
                                    {
                                        Log.LogTrace("TCP Replay request gap {Begin}:{End} TCP Attempts: {Attempts}",
                                            expectedSequence, pkgSequence - 1, _numberOfTcpAttempts);
                                    }
                                    _tcpPending = true;
                                    ThreadPool.QueueUserWorkItem(_ => RecoverFromTcp(expectedSequence, pkgSequence - 1));
                                    _numberOfTcpAttempts++;
                                }
                                else
                                {
                                    _snapshotRecoveryManager.StartRecovery();
                                }
                            }
                        }
                        else
                        {
                            if (Log.IsEnabled(LogLevel.Trace))
                            {
                                Log.LogTrace("Feed {FeedType}:{Feed} | HandleIncrementalPacket: packet that has sequence '{Seq}' has been skipped. Expected sequence '{Expected}'",
                                    feedContext.FeedType, feedContext.Feed, pkgSequence, expectedSequence);
                            }
                        }
                        break;

                    case ChannelState.INITIAL:
                    case ChannelState.OUTOFSYNC:
                        if (pkgSequence <= _lastProcessedSeqNum) return;
                        _buffer.Add(pkgSequence, mdpPacket);
                        _packetsInBufferDuringInitialOrOutOfSync++;
                        if (Log.IsEnabled(LogLevel.Trace))
                        {
                            Log.LogTrace("Feed {FeedType}:{Feed} | HandleIncrementalPacket: current state is '{State}', so the packet with sequence '{Seq}' has been put into buffer",
                                feedContext.FeedType, feedContext.Feed, _currentState, pkgSequence);
                        }
                        break;

                    default:
                        break;
                }
            }
        }

        internal void RecoverIdleFeed()
        {
            lock (_lock)
            {
                if (_currentState is ChannelState.CLOSING or ChannelState.CLOSED || _tcpPending) return;
                if (_currentState == ChannelState.SYNC) SwitchState(ChannelState.OUTOFSYNC);
                _snapshotRecoveryManager.StartRecovery();
            }
        }

        public void PreClose()
        {
            lock (_lock) SwitchState(ChannelState.CLOSING);
        }

        public void Close()
        {
            lock (_lock) SwitchState(ChannelState.CLOSED);
        }

        public ChannelState GetState() => _currentState;

        /// <summary>
        /// Processes a channel-reset message (Consumer&lt;MdpMessage&gt; accept() in Java).
        /// </summary>
        public void Accept(IMdpMessage resetMessage)
        {
            foreach (IChannelListener channelListener in _channelListeners)
                channelListener.OnBeforeChannelReset(_channelId, resetMessage);

            _lastProcessedSeqNum = 0;
            _receivingCycle = false;
            _packetsInBufferDuringInitialOrOutOfSync = 0;
            _numberOfTcpAttempts = 0;
            _buffer.Clear();
            _wasChannelResetInPrcdPacket = true;
            if (_currentState != ChannelState.SYNC)
            {
                SwitchState(ChannelState.SYNC);
                _snapshotRecoveryManager.StopRecovery();
            }

            foreach (IChannelListener channelListener in _channelListeners)
                channelListener.OnFinishedChannelReset(_channelId, resetMessage);
        }

        /// <summary>
        /// Manages snapshot recovery lifecycle.
        /// </summary>
        public interface ISnapshotRecoveryManager
        {
            void StartRecovery();
            void StopRecovery();
        }

        private void SwitchState(ChannelState newState)
        {
            var previous = _currentState;
            _currentState = newState;
            Log.LogDebug("Channel '{ChannelId}' has changed its state from '{PrevState}' to '{NewState}'", _channelId, previous, newState);
            foreach (IChannelListener listener in _channelListeners)
                listener.OnChannelStateChanged(_channelId, previous, newState);
        }

        private bool HasContiguousTail(long cutoff)
        {
            for (long seq = cutoff + 1; seq <= _buffer.GetLastMsgSeqNum(); seq++)
                if (!_buffer.Exist(seq)) return false;
            return true;
        }

        private void ProcessMessagesFromBuffer(MdpFeedContext feedContext)
        {
            // Never advance across a missing packet, even when later packets are available.
            while (_lastProcessedSeqNum < _buffer.GetLastMsgSeqNum())
            {
                var packet = _buffer.Remove(_lastProcessedSeqNum + 1);
                if (packet == null) return;
                _target.HandleIncrementalPacket(feedContext, packet);
                if (_wasChannelResetInPrcdPacket)
                {
                    _wasChannelResetInPrcdPacket = false;
                    return;
                }
                _lastProcessedSeqNum++;
            }
        }

        private void FinishRecovery()
        {
            _packetsInBufferDuringInitialOrOutOfSync = 0;
            _numberOfTcpAttempts = 0;
            if (_currentState is ChannelState.INITIAL or ChannelState.OUTOFSYNC)
                SwitchState(ChannelState.SYNC);
        }

        private void RecoverFromTcp(long begin, long end)
        {
            try
            {
                _tcpMessageRequester!.AskForLostMessages(begin, end, new TcpPacketListenerImpl(this));
            }
            catch (Exception e)
            {
                Log.LogError(e, "Channel {Channel}: TCP replay failed", _channelId);
            }
            lock (_lock)
            {
                _tcpPending = false;
                if (_currentState != ChannelState.OUTOFSYNC) return;
                // A successful logout does not prove every packet arrived. UDP may also
                // have filled the entire gap while the TCP request was outstanding.
                if (HasContiguousTail(_lastProcessedSeqNum))
                {
                    try
                    {
                        ProcessMessagesFromBuffer(_replayContext);
                        FinishRecovery();
                        return;
                    }
                    catch (Exception e)
                    {
                        Log.LogError(e, "Channel {Channel}: failed to replay recovered packets", _channelId);
                    }
                }
                _snapshotRecoveryManager.StartRecovery();
            }
        }

        private sealed class TcpPacketListenerImpl : ITcpPacketListener
        {
            private readonly GapChannelController _controller;

            public TcpPacketListenerImpl(GapChannelController controller) { _controller = controller; }

            public void OnPacket(MdpFeedContext feedContext, MdpPacket mdpPacket)
            {
                _controller.HandleIncrementalPacket(feedContext, mdpPacket);
            }
        }
    }
}
