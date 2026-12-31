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
using Epam.CmeMdp3Handler.Sbe.Message;

namespace Epam.CmeMdp3Handler.MbpWithMbo.Control
{
    /// <summary>
    /// Ring-buffer-style packet store used during gap recovery.
    ///
    /// Java: com.epam.cme.mdp3.control.MDPOffHeapBuffer
    /// Allocate storage only for occupied slots and reuse it across recovery cycles.
    /// A zero length marks an empty slot, leaving the entire UInt32 sequence range usable.
    /// </summary>
    public class MdpOffHeapBuffer : IMdpOffHeapBuffer
    {
        private readonly MdpPacket?[] _data;
        private readonly MdpPacket _resultPacket = MdpPacket.Instance();
        private long _lastMsgSeqNum = 0;

        public MdpOffHeapBuffer(int capacity)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
            _data = new MdpPacket[capacity];
        }

        public bool Exist(long msgSeqNum)
        {
            var packet = _data[Index(msgSeqNum)];
            return packet != null && packet.GetPacketSize() > 0 && packet.GetMsgSeqNum() == msgSeqNum;
        }

        public MdpPacket? Remove(long msgSeqNum)
        {
            if (!Exist(msgSeqNum)) return null;
            var nextPacket = _data[Index(msgSeqNum)]!;
            _resultPacket.Buffer().CopyFrom(nextPacket.Buffer());
            nextPacket.Length(0);
            return _resultPacket;
        }

        public void Add(long msgSeqNum, MdpPacket packet)
        {
            var slot = _data[Index(msgSeqNum)] ??= new MdpPacket(new SbeBufferImpl());
            // A late A/B duplicate must not evict a newer packet after wraparound.
            if (slot.GetPacketSize() > 0 && slot.GetMsgSeqNum() >= msgSeqNum) return;
            slot.Buffer().CopyFrom(packet.Buffer());
            if (msgSeqNum > _lastMsgSeqNum)
                _lastMsgSeqNum = msgSeqNum;
        }

        public long GetLastMsgSeqNum() => _lastMsgSeqNum;

        public void Clear()
        {
            foreach (var packet in _data) packet?.Length(0);
            _lastMsgSeqNum = 0;
        }

        public void Clear(long msgSeqNum)
        {
            if (Exist(msgSeqNum)) _data[Index(msgSeqNum)]!.Length(0);
        }

        private int Index(long msgSeqNum) => (int)(msgSeqNum % _data.Length);
    }
}
