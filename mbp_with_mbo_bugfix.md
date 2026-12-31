已在 **`D:\epam-CmeMdp3Handler-csharp`** 中完成对应修改，同时对照 `D:\java-cme-mdp3-handler` 检查了 `Epam.CmeMdp3Handler.MbpWithMbo` 项目，发现并修复了多处问题。

本次共修改 27 个文件，包括 `Core`、`MbpOnly`、`MbpWithMbo` 和一份差异说明文档。

- 没有引入 IvyBridge 的依赖或业务代码。
- 没有添加单元测试项目或测试文件。
- 保留了原有的 GPL 版权声明。
- 使用仓库外的临时程序进行了验证，**30 项检查全部通过**。
- 修改目前保留在工作区，尚未提交 Git。

## 一、Core 和 MbpOnly 的修改

已经将之前在 `cqg-api` 中针对行情处理库的修复移植过来。

| 修改内容 | 状态 |
|---|---|
| OUTOFSYNC 时保留现有订单簿 | ✅ |
| 避免补到一条 Incremental 就提前恢复 SYNC | ✅ |
| 按连续 RptSeq 回放缓存增量 | ✅ |
| 正确处理 A/B Feed 重复及乱序行情 | ✅ |
| Snapshot 独立构建，成功后替换原订单簿 | ✅ |
| Snapshot 完成增量追赶后才发布完整行情 | ✅ |
| 保留缓存增量的原始 SendingTime | ✅ |
| 区分 ChannelReset 和单合约 BookReset | ✅ |
| 修复 DeleteThru 和 DeleteFrom | ✅ |
| 支持 VWAP、MarketBestBid、MarketBestOffer | ✅ |
| 未知 MDEntryType 记录 Warning 并继续处理 | ✅ |
| 未知类型 Warning 去重 | ✅ |
| 避免 Snapshot Feed 达到周期上限后提前停止 | ✅ |
| 修复退订、重新订阅时残留的增量缓存 | ✅ |

开源版本与当前闭源版本的接口存在一些差异，因此进行了相应适配：

- 使用开源项目现有的 `Microsoft.Extensions.Logging`。
- 保留原有 Snapshot Listener 的参数签名。
- 为普通订单簿和 Implied OrderBook 补充 `GetLastReceivedTime()`。
- 保留原有不带 `sendingTime` 的方法重载，尽量兼容已有调用方。

之前的异步 WebSocket 发布队列、行情缓存副本等修改属于 `IvyBridge.Broker.Connection.CMEMarketData` 业务接入层，在开源库中没有对应模块，因此未移植。

## 二、MbpWithMbo 的检查结果

这个项目和 `MbpOnly` 的恢复机制有很大区别。

| 对比项 | MbpOnly | MbpWithMbo |
|---|---|---|
| 同步粒度 | Instrument | Channel |
| 主要序号 | RptSeq（83） | MsgSeqNum（Packet） |
| 缓存对象 | Incremental Entry | 完整 UDP Packet |
| 恢复方式 | Incremental、Snapshot | TCP Replay、Snapshot |
| 订单簿维护 | 库内部维护 | 主要由上层 Listener 维护 |
| Snapshot 分片 | 普通 MBP Snapshot | 支持 MBO 多 Chunk Snapshot |

因此，`MbpWithMbo` 中没有直接对应的 `_mdHandler.Reset()` 清空订单簿问题，但存在一些更加严重的**丢包恢复和错误同步问题**。

### 1. 严重：增量缓存回放会跳过缺失的 Packet

文件：

`Epam.CmeMdp3Handler.MbpWithMbo/Control/GapChannelController.cs`

原来的代码：

```csharp
for (long expectedSequence = _lastProcessedSeqNum + 1;
     expectedSequence <= _buffer.GetLastMsgSeqNum();
     expectedSequence++)
{
    MdpPacket? mdpPacket = _buffer.Remove(expectedSequence);

    if (mdpPacket != null)
    {
        _target.HandleIncrementalPacket(feedContext, mdpPacket);
        _lastProcessedSeqNum = mdpPacket.GetMsgSeqNum();
    }
}
```

这里有一个非常明显的问题：如果中间某个 Packet 不存在，它会继续处理后面的 Packet。

例如：

```text
已经处理：100
缓存中有：102、104、105
此时收到：101
```

原来的回放结果：

```text
101 → 102 → 跳过103 → 104 → 105
```

此时 `_lastProcessedSeqNum` 已经变成 105。

之后即使 Feed B 补发了 103，也会因为序号小于期望值而被作为重复包丢弃。

**这会造成永久性的行情数据丢失，而且 Channel 仍然可能显示为 SYNC。**

现在改成遇到第一个缺失的 Packet 就立即停止回放：

```text
收到 101：处理 101、102，等待 103
收到 103：处理 103、104、105
```

这个问题在 Java 原版 `GapChannelController.java` 第 263～270 行中也存在。

### 2. 严重：环形缓存没有验证实际的 MsgSeqNum

文件：

`Epam.CmeMdp3Handler.MbpWithMbo/Control/MdpOffHeapBuffer.cs`

原来的代码只检查槽位是否为空：

```csharp
public bool Exist(long msgSeqNum)
{
    MdpPacket packet = _data[Index(msgSeqNum)];
    return !IsPacketEmpty(packet);
}
```

假设环形缓存容量为 1000：

```text
MsgSeqNum 100  → Slot 100
MsgSeqNum 1100 → Slot 100
MsgSeqNum 2100 → Slot 100
```

如果缓存槽位已经被 1100 覆盖，再请求 100 时，原来的实现可能会错误地返回 1100。

同时，较晚到达的旧 Packet 也可能覆盖较新的 Packet。

现在已经修复：

- `Exist()` 验证实际 Packet 序号。
- `Remove()` 只取出序号完全匹配的 Packet。
- `Clear(seqNum)` 不会误删其他序号的 Packet。
- 较旧的重复包不会覆盖较新的包。
- 不再使用 `int.MaxValue` 作为空槽位标志，避免与合法的 UInt32 序号冲突。

### 3. 严重：Snapshot 尚未完整恢复就切换到 SYNC

原来的恢复逻辑大致是：

```text
收到完整 Snapshot Cycle
    ↓
更新 lastProcessedSeqNum
    ↓
停止 Snapshot Feed
    ↓
切换到 SYNC
    ↓
回放缓存中的 Incremental
```

这里的问题是，程序在回放 Incremental 之前就已经宣布恢复同步。

如果缓存中仍然存在缺口，就会出现错误的 `SYNC` 状态。

现在调整为：

```text
收到完整 Snapshot Cycle
    ↓
检查 MBP/MBO Snapshot 是否匹配
    ↓
检查 Snapshot 截止序号之后的缓存是否连续
    ├─ 不连续 → 继续等待下一轮 Snapshot
    └─ 连续
         ↓
       回放缓存
         ↓
       停止 Snapshot Feed
         ↓
       切换到 SYNC
```

### 4. 严重：MBP 和 MBO Snapshot 不匹配仍然恢复同步

原来的代码在发现两份 Snapshot 序号范围不一致时，仅仅打印了一条错误日志：

```csharp
if (mbpSmallest != mboSmallest ||
    mbpHighest != mboHighest)
{
    Log.LogError(...);
}
```

之后仍然继续执行：

```csharp
_lastProcessedSeqNum = _highestSnapshotSequence;
_snapshotRecoveryManager.StopRecovery();
SwitchState(ChannelState.SYNC);
```

这可能导致 MBP 和 MBO 的恢复基准不一致。

现在如果两者序号范围不匹配，将继续等待新的 Snapshot Cycle，而不会直接进入 `SYNC`。

### 5. 严重：不同 Snapshot Cycle 的数据可能被混合

涉及：

- `OffHeapSnapshotCycleHandler.cs`
- `HeapSnapshotCycleHandler.cs`
- `GapChannelController.cs`

MBO Snapshot 可能由多个 Chunk 组成。

例如某个合约有三个分片：

```text
Cycle 1：Chunk 1、Chunk 2，缺少 Chunk 3
Cycle 2：缺少 Chunk 1、Chunk 2，收到 Chunk 3
```

如果上一轮没有正确清理，程序可能把两轮数据拼在一起，错误地认为 Snapshot 已经完整。

另外，原来的 `OffHeapSnapshotCycleHandler.Reset()` 只是清空数组内容，没有完全清除当前周期的合约成员记录。如果两轮合约数量相同，但实际合约发生变化，也可能导致恢复判断错误。

现在已经修复：

- 每轮重新建立有效的 Snapshot 成员记录。
- 防止不同周期的 Chunk 混用。
- 检查非法的 `NoChunks` 和 `CurrentChunk`。
- 缺失分片时不允许恢复同步。
- Snapshot 解码或派发失败时，不将当前周期视为成功。

### 6. 严重：TCP Replay 成功不代表缺口已经补齐

原来的逻辑：

```csharp
if (result)
{
    _controller.SwitchState(ChannelState.SYNC);
    _controller.ProcessMessagesFromBuffer(_feedContext);
}
```

实际 TCP 请求成功返回，不代表所有缺失的 Packet 都已经收到。

现在恢复状态的判断以缓存中实际存在的连续序号为准。

| TCP Replay 情况 | 修改后的行为 |
|---|---|
| TCP 成功，缺失包全部补齐 | 回放并恢复 SYNC |
| TCP 成功，但仍缺少部分 Packet | 启动 Snapshot Recovery |
| TCP 失败，但 UDP A/B 已补齐 | 正常回放并恢复 |
| TCP 失败，仍存在缺口 | 启动 Snapshot Recovery |
| TCP 请求抛出异常 | 记录错误并尝试 Snapshot Recovery |
| Channel 已关闭 | 不再执行恢复状态切换 |

同时修复了丢包数量计算中少算一个 Packet 的问题。

### 7. TCP Receive 没有正确处理分段读取

文件：

`Epam.CmeMdp3Handler.Core/Core/Channel/Tcp/MdpTcpChannel.cs`

原来：

```csharp
int bytesRead = _stream.Read(buffer, 0, length);
```

TCP 是字节流，单次 `Read()` 不保证读取到请求的全部字节。

例如要求读取 1024 字节，完全可能第一次只读取到 500 字节，而剩余 524 字节随后才到达。

原来的实现可能因此错误地判定 TCP Replay 失败。

现在改成：

```csharp
_stream.ReadExactly(buffer, 0, length);
return length;
```

并增加了：

- TCP 读取和写入超时。
- Packet 长度合法性检查。
- 未知 TCP 响应模板的空引用保护。

这一项使用本机 TCP Loopback 实际模拟了分段发送，验证通过。

### 8. BookReset 和 ChannelReset 混淆

`MbpWithMbo` 中也存在之前 `MbpOnly` 的类似问题。

现在按照 Template 区分：

| Template | 处理方式 |
|---|---|
| 4 — ChannelReset | 重置整个 Channel |
| 46 — MBP Incremental | 按 SecurityID 路由 |
| 47 — MBO Incremental | 按 SecurityID 路由 |
| 64 — MBP LongQty Incremental | 按 SecurityID 路由 |

单个合约的 `J` 不再触发整个 Channel 的缓存清空和序号重置。

另外还修复了：

- 非法 `ReferenceID` 导致错误关联 MBP Entry。
- `ReferenceID = 0` 导致读取错误的数据偏移。
- 未知增量 `MDEntryType` 的告警去重和跳过处理。
- Heartbeat 被错误地当成 Snapshot 或 SecurityDefinition 处理。
- 默认 MBO Template ID 列表反复创建的问题。

## 三、额外发现的内存占用问题

这个问题值得特别关注。

原来的 `MbpWithMbo` 默认配置：

```csharp
public const int DefIncrQueueSize = 15000;
```

而每个 `MdpPacket` 的默认缓冲区：

```csharp
public const int MDP_PACKET_MAX_SIZE = 32768;
```

原来的 `MdpOffHeapBuffer` 会在初始化时预先创建全部 Packet 缓冲区。

仅计算长期保留的 Packet 数据数组：

```text
15000 × 32768
= 491,520,000 bytes
≈ 468.75 MiB
```

也就是说，**单个 Channel 仅增量恢复缓存就可能预先占用约 469 MiB 内存。**

| Channel 数量 | 原先仅 Packet 缓存的理论预分配量 |
|---:|---:|
| 1 | 468.75 MiB |
| 5 | 2.29 GiB |
| 10 | 4.58 GiB |
| 20 | 9.16 GiB |

以上还没有计算其他对象、Snapshot 元数据、接收缓冲区等内存。

现在改为：

- 初始化时只创建槽位引用数组。
- 实际需要缓存 Packet 时才分配对应的数据空间。
- 按实际 Packet 长度分配。
- 后续循环使用已分配的空间。
- 清空缓存时通过长度标志置空，不再反复复制完整的 32 KB 空 Packet。

另外，MBO Snapshot 原来为每个合约预分配至少 400 个 `long` 的 Chunk 数组，现在改为按实际 Chunk 数量分配。

以上是依据原有分配逻辑得到的理论计算，尚未进行实际生产环境的内存压力测试。

## 四、并发和 Feed 生命周期修复

检查过程中还发现了部分 Java 转 C# 后的并发处理问题。

| 问题 | 处理结果 |
|---|---|
| 合约注册和行情读取并发操作普通 Dictionary | 改用 ConcurrentDictionary |
| 多个 Feed 共用可变的 SecurityDescription 解码对象 | 使用各自 FeedContext 的对象 |
| Feed 字典读写缺少统一同步 | 增加锁保护 |
| 只启动 A 或 B 单路 Feed 时，Idle 检查不生效 | 已修复 |
| Idle Recovery 启动时 Channel 仍为 SYNC | 已修复 |
| Channel 关闭时遗漏 Instrument Feed | 已修复 |
| 关闭过程中异步 TCP 恢复可能重新切换状态 | 已增加状态检查 |
| 修改订阅标记时错误清空已有盘口 | 已修复 |
| 使用 XOR 删除订阅标记，可能反而新增订阅 | 改为按位清除 |
| 同步恢复和 Idle 检查具有锁顺序反转风险 | 已调整 |

## 五、验证结果

按照你的要求，没有在开源库中加入单元测试项目。

本次使用独立的临时回放程序，引用开源库的实际项目，并使用 CME SBE 模板构造二进制 Packet。

临时验证程序位于：

```text
C:\Users\Ding\AppData\Local\Temp\opencode\epam-mdp-smoke
```

### MbpOnly 验证

| 场景 | 结果 |
|---|---|
| 初始 Snapshot 加载 | ✅ |
| 最后一个合约恢复后 Channel 进入 SYNC | ✅ |
| 重复删除订阅标记不损坏盘口 | ✅ |
| Incremental 缺口检测 | ✅ |
| A/B 补包、去重、原始发送时间及深度保留 | ✅ |
| 未知 MDEntryType 和 DeleteThru | ✅ |
| DeleteFrom | ✅ |
| 不完整 Snapshot 保持恢复状态 | ✅ |
| Snapshot 加 Incremental 回放恢复 | ✅ |

### MbpWithMbo 验证

| 场景 | 结果 |
|---|---|
| 环形缓存槽位冲突 | ✅ |
| `int.MaxValue` 合法序号 | ✅ |
| 不完整 Snapshot Cycle | ✅ |
| 合约数量不变但成员变化 | ✅ |
| 非法 Chunk 和 Heartbeat | ✅ |
| MBP/MBO Snapshot 序号不匹配 | ✅ |
| 不同周期的 Chunk 隔离 | ✅ |
| 完整 MBO Snapshot 恢复 | ✅ |
| 缓存回放遇到缺口立即停止 | ✅ |
| 缺口补齐后连续回放 | ✅ |
| Snapshot 后仍有缺口时禁止 SYNC | ✅ |
| Snapshot 后连续回放恢复 | ✅ |
| 单合约 BookReset 隔离 | ✅ |
| 非法 ReferenceID 后继续处理合法 Entry | ✅ |
| MBO-only Template 47 | ✅ |
| 未知 MDEntryType | ✅ |
| 缓存回放中的 ChannelReset | ✅ |

### TCP 验证

| 场景 | 结果 |
|---|---|
| TCP Replay 完整补齐 | ✅ |
| TCP 返回成功但缺包，回退 Snapshot | ✅ |
| TCP 请求异常，回退 Snapshot | ✅ |
| TCP 分段读取 | ✅ |

**合计 30 项，全部通过。**

这些是离线二进制回放、模拟 TCP Replay 以及本机 TCP 分段读取验证，尚未连接 CME 实际 MBO 行情源进行长时间运行验证。

### 编译结果

已执行：

```powershell
dotnet build CmeMdp3Handler.sln -c Release --no-restore
```

整个解决方案编译成功，0 个错误。完整编译时有一个原有的 `CS0414` 未使用字段警告，位于 `DefaultScheduledServiceHolder.cs`。

`git diff --check` 同样通过。

## 六、关于 Java 原版的结论

这次检查发现，问题并不完全来自 Java 转 C# 的过程。

**部分是 Java 原版本身就存在的恢复逻辑缺陷：**

- 缓存回放跨过缺失的 Packet。
- TCP Replay 完成后过早进入 SYNC。
- MBP/MBO Snapshot 不匹配时仅记录日志。
- Snapshot 恢复完成前过早切换同步状态。
- 合约级 BookReset 与 ChannelReset 混淆。

**另一部分则是 C# 转换后需要额外处理的问题：**

- TCP `NetworkStream.Read()` 的短读。
- 托管内存下的大规模 Packet 预分配。
- 普通 Dictionary 的并发访问。
- Feed 线程和恢复操作的生命周期管理。

已同步更新开源库中的 `JAVA_TO_CSHARP_DIFFERENCES.md`，说明新的环形缓冲区实现与 Java 原版的差异。

目前所有修改都在 `D:\epam-CmeMdp3Handler-csharp` 的 `develop` 分支工作区中，未执行 `git add`、`commit` 或 `push`。