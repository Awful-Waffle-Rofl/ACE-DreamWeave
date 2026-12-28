using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;

using log4net;

using ACE.Common;
using ACE.Common.Performance;
using ACE.Database;
using ACE.Database.Models.Shard;
using ACE.DatLoader;
using ACE.Entity.Enum;
using ACE.Server.WorldObjects;
using ACE.Server.Managers;
using ACE.Server.Network.Enum;
using ACE.Server.Network.GameEvent.Events;
using ACE.Server.Network.GameMessages.Messages;
using ACE.Server.Network.GameMessages;
using ACE.Server.Network.Managers;

namespace ACE.Server.Network
{
    public partial class Session
    {
        private static readonly ILog log = LogManager.GetLogger(System.Reflection.MethodBase.GetCurrentMethod().DeclaringType);

        public IPEndPoint EndPointC2S { get; }

        public IPEndPoint EndPointS2C { get; private set; }

        /// <summary>
        /// The client's real IP address, which every per-IP policy reads (session cap, account IPs, IP limit households,
        /// reward, World Event and puzzle keys). For a session from a Server.Network.TrustedProxyAddresses relay it is the
        /// Simple Proxy Protocol header's client address; otherwise it is EndPointC2S.Address. Set once, in the
        /// constructor. EndPointC2S stays the transport endpoint (the relay's, when proxied).
        /// </summary>
        public IPAddress ClientAddress { get; }

        /// <summary>The proxy header received on the C2S listener, echoed in front of every reply sent there. Null when not proxied.</summary>
        public SimpleProxyProtocolHeader ProxyHeaderC2S { get; }

        /// <summary>The proxy header received with the ConnectResponse on the S2C listener, echoed in front of every reply sent there.</summary>
        public SimpleProxyProtocolHeader ProxyHeaderS2C { get; private set; }

        /// <summary>True when this session arrived through a trusted proxy.</summary>
        public bool ViaProxy => ProxyHeaderC2S != null;

        /// <summary>
        /// ClientAddress for displays and log lines: the bare address, exactly as EndPointC2S.Address printed before, or
        /// "203.0.113.7 via proxy 172.30.0.10:50000" for a proxied session. Empty when there is no address.
        /// </summary>
        public string ClientAddressText => ViaProxy ? $"{ClientAddress} via proxy {EndPointC2S}" : ClientAddress?.ToString();

        public NetworkSession Network { get; set; }

        public uint GameEventSequence { get; set; }

        public SessionState State { get; set; }


        public uint AccountId { get; private set; }

        public string Account { get; private set; }

        public string LoggingIdentifier { get; private set; } = "Unverified";

        public AccessLevel AccessLevel { get; private set; }

        public List<Character> Characters { get; } = new List<Character>();

        public Player Player { get; private set; }


        public DateTime logOffRequestTime;

        public DateTime lastCharacterSelectPingReply;

        public SessionTerminationDetails PendingTermination { get; set; } = null;

        public string BootSessionReason { get; private set; }

        public bool DatWarnCell;
        public bool DatWarnPortal;
        public bool DatWarnLanguage;

        /// <summary>
        /// This boolean is set to true if GameMessageDDDBeginDDD is sent to the client. Used to determine when response is needed for DDD_EndDDD
        /// </summary>
        public bool BeginDDDSent;
        /// <summary>
        /// The time at which the BeginDDD message was sent to the client. Used to determine when to start processing dddDataQueue initially.
        /// </summary>
        public DateTime BeginDDDSentTime;
        /// <summary>
        /// Queue for data files missing at time of connection (Portal/Cell/Language DAT), and data files requested by client (Cell DAT)
        /// </summary>
        private Queue<(uint DatFileId, DatDatabaseType DatDatabaseType)> dddDataQueue;
        /// <summary>
        /// The rate at which ProcessDDDQueue executes (and sends DDD patch data out to client)
        /// </summary>
        private static readonly RateLimiter dddDataQueueRateLimiter = new RateLimiter(1000, TimeSpan.FromMinutes(1));

        /// <summary>
        /// Rate limiter for /passwd command
        /// </summary>
        public DateTime LastPassTime { get; set; }

        /// <summary>
        /// 0 until this session's first LoginRequest is accepted for handling, then 1 forever.
        /// See <see cref="TryBeginLoginRequest"/>.
        /// </summary>
        private int loginRequestAccepted;

        /// <summary>
        /// True exactly once per Session: the first LoginRequest wins, every later one on the same session
        /// is ignored. Each accepted LoginRequest starts a Task doing an account lookup, a bcrypt verify and
        /// possibly an account auto-create, so without this a client could queue any number of them on one
        /// session before the first one finished. Once-per-session rather than once-in-flight because a
        /// legitimate retry never needs this session again: a LoginRequest arriving after the handshake has
        /// moved on is routed by NetworkManager to RemoveSession (the client then starts a fresh Session with
        /// its own flag), and every failed login terminates the session (AuthenticationHandler). Interlocked,
        /// because the check must stay atomic whatever thread the packet is processed on.
        /// </summary>
        public bool TryBeginLoginRequest()
        {
            return Interlocked.Exchange(ref loginRequestAccepted, 1) == 0;
        }

        // Pending-teleport diagnostics (Player TELEPORT_PENDING / TELEPORT_ABANDONED): every GameAction dispatched for
        // this session. Written on the world thread by InboundMessageManager.HandleGameAction and read from the
        // player's landblock thread, so Interlocked. Diagnostics only.
        private long gameActionsReceived;
        private int lastGameActionOpcode = -1;
        private long lastGameActionTicks;

        public void NoteGameActionReceived(int opcode)
        {
            Interlocked.Increment(ref gameActionsReceived);
            Interlocked.Exchange(ref lastGameActionOpcode, opcode);
            Interlocked.Exchange(ref lastGameActionTicks, DateTime.UtcNow.Ticks);
        }

        /// <summary>
        /// Fills a teleport diagnostics snapshot from this session and its network. Leaves Available false when there is
        /// no network to read.
        /// </summary>
        public void FillTeleportDiagnostics(ref ACE.Server.Entity.TeleportNetSnapshot snapshot, bool includeDepths)
        {
            var network = Network;
            if (network == null)
                return;

            network.FillTeleportDiagnostics(ref snapshot, includeDepths);

            snapshot.GameActions = Interlocked.Read(ref gameActionsReceived);
            snapshot.LastGameActionOpcode = Volatile.Read(ref lastGameActionOpcode);
            snapshot.LastGameActionTicks = Interlocked.Read(ref lastGameActionTicks);
            snapshot.Available = true;
        }

        /// <summary>Zeroes the network's "since teleport start" peaks (see NetworkSession.ResetArrivalPeaks).</summary>
        public void ResetArrivalPeaks()
        {
            Network?.ResetArrivalPeaks();
        }

        /// <summary>When this session object was created (the client's first packet). Logging only.</summary>
        public DateTime CreatedUtc { get; } = DateTime.UtcNow;

        /// <param name="proxyHeader">The Simple Proxy Protocol header the session's first datagram carried, or null when the
        /// endpoint is not a trusted proxy. Login rejections build a temporary session with it, so they carry it too.</param>
        public Session(ConnectionListener connectionListener, IPEndPoint endPoint, ushort clientId, ushort serverId, SimpleProxyProtocolHeader proxyHeader = null)
        {
            EndPointC2S = endPoint;
            ProxyHeaderC2S = proxyHeader;
            ClientAddress = proxyHeader?.ClientAddress ?? endPoint?.Address;
            Network = new NetworkSession(this, connectionListener, clientId, serverId);
        }

        /// <summary>
        /// The dropped-session line's appended tail. APPEND ONLY: external log parsers read the leading fields, so
        /// nothing before " | " may move. Never throws.
        /// </summary>
        private string DropDiagnostics()
        {
            try
            {
                var now = DateTime.UtcNow;
                var player = Player;
                var location = player?.Location;

                var lastInboundTicks = Network?.LastPacketReceivedTicks ?? 0;
                var sinceInbound = lastInboundTicks == 0 ? "na" : TimeSpan.FromTicks(now.Ticks - lastInboundTicks).TotalSeconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture);
                var connAge = ((long)(now - CreatedUtc).TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);

                var pendingDeletes = 0;
                long ledgerEvictions = 0;
                player?.GetClientObjectBookDiagnostics(out pendingDeletes, out ledgerEvictions);

                return $" | cell=0x{location?.Cell ?? 0:X8} inst=0x{location?.Instance ?? 0:X8} sinceInboundS={sinceInbound} connAgeS={connAge} " +
                       $"creates={Network?.CreateObjectsEnqueued ?? 0} distinctCreated={Network?.DistinctCreated ?? 0}{((Network?.DistinctCreatedCapped ?? false) ? "+" : "")} " +
                       $"pendingDeletes={pendingDeletes} teleporting={((player?.Teleporting ?? false) ? 1 : 0)} ledgerEvictions={ledgerEvictions}{dropRingTail}";
            }
            catch (Exception)
            {
                return " | diagnostics-unavailable" + dropRingTail;
            }
        }

        // " ring=<rid>" when DropSession took an outbound ring dump, else empty. Appended last on the dropped line.
        private string dropRingTail = "";

        /// <summary>
        /// Takes the outbound ring dump for this drop, if the reason calls for one (OutboundRingMonitor.OnDrop), and
        /// returns the tail that links the dropped line to it. Never throws.
        /// </summary>
        private string TakeOutboundRingDump(SessionTerminationReason reason)
        {
            var rid = OutboundRingMonitor.OnDrop(this, reason);
            return rid == null ? "" : " ring=" + rid;
        }


        private bool CheckState(ClientPacket packet)
        {
            if (packet.Header.HasFlag(PacketHeaderFlags.LoginRequest) && State != SessionState.AuthLoginRequest)
                return false;

            if (packet.Header.HasFlag(PacketHeaderFlags.ConnectResponse) && State != SessionState.AuthConnectResponse)
                return false;

            if (packet.Header.HasFlag(PacketHeaderFlags.AckSequence | PacketHeaderFlags.TimeSync | PacketHeaderFlags.EchoRequest | PacketHeaderFlags.Flow) && State == SessionState.AuthLoginRequest)
                return false;

            return true;
        }

        public void ProcessPacket(ClientPacket packet, int dataSize)
        {
            if (!CheckState(packet))
                return;

            Network.ProcessPacket(packet, dataSize);
        }


        /// <summary>
        /// This will send outgoing packets as well as the final logoff message.
        /// </summary>
        public void TickOutbound()
        {
            try
            {
                // Check if the player has been booted
                if (PendingTermination != null)
                {
                    if (PendingTermination.TerminationStatus == SessionTerminationPhase.Initialized)
                    {
                        State = SessionState.TerminationStarted;
                        Network.Update(); // boot messages may need sending
                        if (DateTime.UtcNow.Ticks > PendingTermination.TerminationEndTicks)
                            PendingTermination.TerminationStatus = SessionTerminationPhase.SessionWorkCompleted;
                    }
                    return;
                }

                if (State == SessionState.TerminationStarted)
                    return;

                // Checks if the session has stopped responding.
                if (DateTime.UtcNow.Ticks >= Network.TimeoutTick)
                {
                    // The Session has reached a timeout.  Send the client the error disconnect signal, and then drop the session
                    Terminate(SessionTerminationReason.NetworkTimeout);
                    return;
                }

                Network.Update();

                // Live server seemed to take about 6 seconds. 4 seconds is nice because it has smooth animation, and saves the user 2 seconds every logoff
                // This could be made 0 for instant logoffs.
                if (logOffRequestTime != DateTime.MinValue && logOffRequestTime.AddSeconds(6) <= DateTime.UtcNow)
                    SendFinalLogOffMessages();

                // This section deviates from known retail pcaps/behavior, but appears to be the least harmful way to work around something that seemingly didn't occur to players using ThwargLauncher connecting to retail servers.
                // In order to prevent the launcher from thinking the session is dead, we will send a Ping Response every 100 seconds, this will in effect make the client appear active to the launcher and allow players to create characters in peace.
                if (State == SessionState.AuthConnected) // TODO: why is this needed? Why didn't retail have this problem? Is this fuzzy memory?
                {
                    if (lastCharacterSelectPingReply == DateTime.MinValue)
                        lastCharacterSelectPingReply = DateTime.UtcNow.AddSeconds(100);
                    else if (DateTime.UtcNow > lastCharacterSelectPingReply)
                    {
                        Network.EnqueueSend(new GameEventPingResponse(this));
                        lastCharacterSelectPingReply = DateTime.UtcNow.AddSeconds(100);
                    }
                }
                else if (lastCharacterSelectPingReply != DateTime.MinValue)
                    lastCharacterSelectPingReply = DateTime.MinValue;

                ProcessDDDQueue();
            }
            catch (Exception ex)
            {
                log.WarnFormat("Session TickOutbound {0} that threw an exception.", EndPointC2S);
                log.Warn(ex);
            }
        }


        public void SetAccount(uint accountId, string account, AccessLevel accountAccesslevel)
        {
            AccountId = accountId;
            Account = account;
            AccessLevel = accountAccesslevel;
        }

        public void UpdateCharacters(IEnumerable<Character> characters)
        {
            Characters.Clear();

            Characters.AddRange(characters);

            CheckCharactersForDeletion();
        }

        public void CheckCharactersForDeletion()
        {
            for (int i = Characters.Count - 1; i >= 0; i--)
            {
                if (Characters[i].DeleteTime > 0 && Time.GetUnixTime() > Characters[i].DeleteTime)
                {
                    Characters[i].IsDeleted = true;

                    DatabaseManager.Shard.SaveCharacter(Characters[i], new ReaderWriterLockSlim(), null);

                    PlayerManager.ProcessDeletedPlayer(Characters[i].Id);

                    Characters.RemoveAt(i);
                }
            }
        }

        public void InitSessionForWorldLogin()
        {
            GameEventSequence = 1;
        }

        public void SetAccessLevel(AccessLevel accountAccesslevel)
        {
            AccessLevel = accountAccesslevel;
        }

        public void SetPlayer(Player player)
        {
            Player = player;
        }


        /// <summary>
        /// Log off the player normally
        /// </summary>
        public void LogOffPlayer(bool forceImmediate = false)
        {
            if (Player == null) return;

            // Character database objects are not cached. Each session gets a new character entity and dbContext from ShardDatabase.
            // To ensure the latest version of the character is saved before any new logins pull these records again, we queue a save here if necessary, at the instant logoff is requested.
            if (Player.CharacterChangesDetected)
                Player.SaveCharacterToDatabase();

            if (logOffRequestTime == DateTime.MinValue)
            {
                var result = Player.LogOut(false, forceImmediate);

                if (result)
                    logOffRequestTime = DateTime.UtcNow;
            }
        }

        private void SendFinalLogOffMessages()
        {
            // If we still exist on a landblock, we can't exit yet.
            if (Player?.CurrentLandblock != null)
                return;

            logOffRequestTime = DateTime.MinValue;

            // It's possible for a character change to happen from a GameActionSetCharacterOptions message.
            // This message can be received/processed by the server AFTER LogOfPlayer has been called.
            // What that means is, we could end up with Character changes after the Character has been saved from the initial LogOff request.
            // To make sure we commit these additional changes (if any), we check again here
            if (Player?.CharacterChangesDetected ?? false)
                Player?.SaveCharacterToDatabase();

            Player = null;

            if (!ServerManager.ShutdownInProgress)
            {
                Network.EnqueueSend(new GameMessageCharacterLogOff());

                CheckCharactersForDeletion();

                Network.EnqueueSend(new GameMessageCharacterList(Characters, this));

                GameMessageServerName serverNameMessage = new GameMessageServerName(ConfigManager.Config.Server.WorldName, PlayerManager.GetOnlineCount(), (int)ConfigManager.Config.Server.Network.MaximumAllowedSessions);
                Network.EnqueueSend(serverNameMessage);
            }

            State = SessionState.AuthConnected;
        }

        public void Terminate(SessionTerminationReason reason, GameMessage message = null, ServerPacket packet = null, string extraReason = "")
        {
            // TODO: graceful SessionTerminationReason.AccountBooted handling

            if (packet != null)
            {
                Network.EnqueueSend(packet);
            }
            if (message != null)
            {
                Network.EnqueueSend(message);
            }
            PendingTermination = new SessionTerminationDetails()
            {
                ExtraReason = extraReason,
                Reason = reason
            };

            // /netcapture: auto-dump a flagged character's ring. One volatile read when nobody is flagged.
            if (NetCapture.AnyFlagged)
            {
                var guid = Player?.Guid.Full ?? 0u;
                if (guid != 0)
                {
                    var why = reason.ToString();
                    if (!string.IsNullOrWhiteSpace(extraReason))
                        why += "-" + extraReason;
                    NetCapture.OnSessionTerminate(guid, EndPointC2S?.ToString(), why);
                }
            }
        }

        public void DropSession()
        {
            if (PendingTermination == null || PendingTermination.TerminationStatus != SessionTerminationPhase.SessionWorkCompleted) return;

            if (PendingTermination.Reason != SessionTerminationReason.PongSentClosingConnection)
            {
                var reason = PendingTermination.Reason;
                string reas = (reason != SessionTerminationReason.None) ? $", Reason: {reason.GetDescription()}" : "";
                if (!string.IsNullOrWhiteSpace(PendingTermination.ExtraReason))
                {
                    reas = reas + ", " + PendingTermination.ExtraReason;
                }
                // snapshot the outbound ring before the line, so the line can name the dump; resources are released below
                dropRingTail = TakeOutboundRingDump(reason);
                if (WorldManager.WorldStatus == WorldManager.WorldStatusState.Open)
                    log.Info($"Session {Network?.ClientId}\\{EndPointC2S} dropped. Account: {Account}, Player: {Player?.Name}{reas}{DropDiagnostics()}");
                else
                    log.DebugFormat("Session {0}\\{1} dropped. Account: {2}, Player: {3}{4}{5}", Network?.ClientId, EndPointC2S, Account, Player?.Name, reas, DropDiagnostics());
            }

            if (Player != null)
            {
                LogOffPlayer();

                // We don't want to set the player to null here. Because the player is still on the network, it may still enqueue work onto it's session.
                // Some network message objects will reference session.Player in their construction. If we set Player to null here, we'll throw exceptions in those cases.

                // At this point, if the player was on a landblock, they'll still exist on that landblock until the logout animation completes (~6s).
            }

            NetworkManager.RemoveSession(this);

            // This is a temp fix to mark the Session.Network portion of the Session as released
            // What this means is that we will release any network related resources, as well as avoid taking on additional resources
            // In the future, we should set Network to null and funnel Network communication through Session, instead of accessing Session.Network directly.
            Network.ReleaseResources();
        }


        public void SendCharacterError(CharacterError error)
        {
            Network.EnqueueSend(new GameMessageCharacterError(error));
        }

        /// <summary>
        /// Sends a broadcast message to the player
        /// </summary>
        public void WorldBroadcast(string broadcastMessage)
        {
            var worldBroadcastMessage = new GameMessageSystemChat(broadcastMessage, ChatMessageType.WorldBroadcast);
            Network.EnqueueSend(worldBroadcastMessage);
        }


        /// <summary>Sets the S2C endpoint and the proxy header that arrived with the ConnectResponse (null when not proxied).</summary>
        public void SetS2CEndpoint(IPEndPoint endPoint, SimpleProxyProtocolHeader proxyHeader)
        {
            ProxyHeaderS2C = proxyHeader;
            EndPointS2C = endPoint;
        }
      
        /// <summary>
        /// This will enqueue a file to be sent by ProcessDDDQueue.
        /// </summary>
        public bool AddToDDDQueue(uint datFileId, DatDatabaseType datDatabaseType)
        {
            if (dddDataQueue == null)
                dddDataQueue = new();

            //Network.EnqueueSend(new GameMessageDDDDataMessage(datFileId, datDatabaseType);
            dddDataQueue.Enqueue((datFileId, datDatabaseType));

            return true;
        }

        /// <summary>
        /// This will Network.EnqueueSend queued data files from DDDManager/DDDHandler.
        /// </summary>
        private void ProcessDDDQueue()
        {
            if (dddDataQueue == null)
                return;

            if (dddDataQueueRateLimiter.GetSecondsToWaitBeforeNextEvent() > 0)
                return;

            // give a few seconds breathing room for BeginDDD pack to be sent and arrive before starting transmission from queue
            if (BeginDDDSentTime != DateTime.MinValue && DateTime.UtcNow < BeginDDDSentTime.AddSeconds(5))
                return;

            if (BeginDDDSentTime != DateTime.MinValue)
                BeginDDDSentTime = DateTime.MinValue;

            var success = dddDataQueue.TryDequeue(out var dataFile);
            if (success)
            {
                //Console.WriteLine($"{Account}.ProcessDDDQueue: 0x{dataFile.DatFileId:X8}, {dataFile.DatDatabaseType}; Remaining in Queue: {dddDataQueue.Count}");
                Network.EnqueueSend(new GameMessageDDDDataMessage(dataFile.DatFileId, dataFile.DatDatabaseType));
                dddDataQueueRateLimiter.RegisterEvent();
            }
        }
    }
}
