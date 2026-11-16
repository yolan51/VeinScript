using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Vein.Compiler.Ir;

/// Cross-MACHINE messaging between VeinScript programs — the sibling of [ConsoleBus], which does the
/// same job over named pipes on one machine. Both sit under the same `@Send`/`@Message` vocabulary, so a
/// program does not choose a transport: it addresses an IDENTITY and the routing table decides.
///
/// **Connections are persistent and bidirectional, and that is what makes this work over the internet.**
/// The first design opened a connection per message and closed it, so a reply was a NEW outbound
/// connection to the sender's address. Behind NAT that address is not reachable — the IP belongs to the
/// router and the advertised port is the peer's private one, forwarded by nothing — so a peer behind NAT
/// could send to a public server and never receive. Now a reply travels back down the socket the sender
/// already opened, which is the one path NAT is guaranteed to allow: it is the connection NAT itself set
/// up. A client needs no port forwarding, no public address, and no open inbound port at all.
///
/// **Every frame is encrypted.** The pipe bus could be plaintext and unauthenticated because a pipe name
/// is machine-local, so "who may claim to be #Main" was bounded by "who is logged into this machine". A
/// TCP port crossing the internet is bounded by nothing, so the whole payload — the claimed identity
/// included — is sealed with AES-256-GCM under a key derived from the pre-shared secret by HKDF.
///
/// GCM authenticates as well as encrypts, so it REPLACES the HMAC this used to carry rather than sitting
/// beside it: a frame that decrypts was written by someone holding the key, and one that was tampered
/// with does not decrypt at all. That is what keeps `audience` — the language's declared networking scope
/// (KEYWORDS.md) — a real barrier rather than advice.
///
/// What that buys: SECRECY (nothing readable on the wire but the frame length), AUTHENTICITY (`from` is a
/// mark held by someone with the key), INTEGRITY (GCM's tag), FRESHNESS (a timestamp window plus a nonce
/// cache, because decryption alone does not stop a captured frame being replayed).
///
/// What it is NOT is TLS, and the difference is worth stating: there is **no forward secrecy** — one
/// static key protects every session, so anyone who later learns the secret can decrypt traffic they
/// captured earlier — and **no certificate identity**, so peers are only as distinct as their shared
/// secret makes them. For a mesh whose machines you control this is the right trade; for anything else,
/// terminate it under real TLS.
public sealed class NetBus : IDisposable
{
    /// Bumped from VEIN1: the frame is encrypted now, so the format is not backward compatible.
    private const string Magic = "VEIN2";

    /// A FAST frame — one UDP datagram (`@Send { fast: true }`). Its own magic, so a captured datagram can
    /// never be replayed down a TCP connection as a reliable frame, nor the other way round.
    private const string FastMagic = "VEIN2F";

    /// The largest fast frame sent as a datagram. Under any internet path's MTU, so it is never split into
    /// fragments (one lost fragment loses the whole datagram); a longer line goes over TCP instead.
    private const int MaxDatagram = 1200;

    /// AES-GCM sizes. A 96-bit nonce is the size GCM is defined for; the tag is its full 128 bits.
    private const int NonceSize = 12;
    private const int TagSize = 16;

    /// The port a peer is reached on when its address names no port.
    public const int DefaultPort = 9700;

    /// How far apart the two clocks may be before a frame is refused.
    private static readonly TimeSpan Skew = TimeSpan.FromSeconds(30);

    /// A cap on one frame, so a hostile or confused sender cannot ask us to allocate a gigabyte.
    private const int MaxFrame = 4 * 1024 * 1024;

    /// A route to a peer: where to DIAL it, and the secret that talks to it. A route is only needed to
    /// open the first connection — after that the socket is the route.
    internal sealed record Route(string Host, int Port, string Key);

    /// ONE NETWORK: its routes, its live sockets, its fast routes, its outboxes, and the listener that serves
    /// what comes back down a socket it dialled. Each game keeps its own (Interp, HostedNet), so two games in one
    /// process never share a socket: The Horizon's lobby keeps its chat while a world visited through a gate
    /// hosts its co-op, and the world closing (F10) drops only the world's connections. It was all static, one
    /// network per process; `Shared` is that network still, for the static calls below and the tests.
    public sealed class Scope
    {
        public static readonly Scope Shared = new();

        internal readonly Dictionary<string, Route> Routes = new(StringComparer.Ordinal);
        internal readonly object RouteLock = new();
        /// peer name → the live socket to it. Preferred over dialling, always: it is the only route that
        /// works when the peer is behind NAT, and it is cheaper when it is not.
        internal readonly Dictionary<string, Conn> Live = new(StringComparer.Ordinal);
        internal readonly object LiveLock = new();
        /// peer name → where its fast frames come from, learned from its first datagram that verified. A
        /// reply goes back to exactly that address, which is the one a NAT in front of the peer will let in.
        internal readonly Dictionary<string, IPEndPoint> FastRoutes = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, Outbox> Outboxes = new(StringComparer.Ordinal);
        /// This network's listen port, or 0 when it never called @Listen. Advertised in every frame so a peer
        /// on a dialable network can reach us later without being configured. A NAT'd peer simply never has
        /// this used against it, because its live socket is preferred.
        internal int SelfPortValue;
        /// The bus serving this network, so a connection opened by `Send` can deliver what comes back down it.
        internal NetBus? Current;

        public int SelfPort => SelfPortValue;

        /// Register how to reach <paramref name="name"/>. `at` is "host" or "host:port".
        public bool Link(string name, string at, string key)
        {
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(at)) return false;
            string host = at.Trim();
            int port = DefaultPort;

            // Split on the LAST colon so an IPv6 literal is not shredded by its own separators; a bracketed
            // [::1]:9700 keeps the split correct because the bracket closes before the port colon.
            int colon = host.LastIndexOf(':');
            if (colon > 0 && colon < host.Length - 1 && host.IndexOf(']') < colon &&
                int.TryParse(host[(colon + 1)..], out var p))
            {
                host = host[..colon];
                port = p;
            }
            host = host.Trim().Trim('[', ']');
            if (host.Length == 0 || port is <= 0 or > 65535) return false;
            lock (RouteLock) Routes[name] = new Route(host, port, key);
            return true;
        }

        /// True when `name` can be reached over the network — either a socket is open to it, or we know
        /// where to dial it. This is what makes @Send prefer the wire over the pipe.
        public bool IsRemote(string name)
        {
            lock (LiveLock) if (Live.TryGetValue(name, out var l) && l.Alive) return true;
            lock (RouteLock) return Routes.ContainsKey(name);
        }

        /// Where `name` is, as this side sees it: the IP its live socket comes from, else the host it was linked at
        /// ("" when neither). A server tells a party where its leader is from this (@Message's `address`).
        public string AddressOf(string name)
        {
            lock (LiveLock)
                if (Live.TryGetValue(name, out var l) && l.Alive && l.Client.Client.RemoteEndPoint is IPEndPoint ep)
                    return (ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4() : ep.Address).ToString();
            lock (RouteLock) return Routes.TryGetValue(name, out var r) ? r.Host : "";
        }

        /// Forget where peers can be DIALLED while keeping every open socket. This is the NAT situation
        /// expressed exactly: a peer we cannot dial, connected by a socket it opened. A reply that still
        /// arrives afterwards can only have travelled back down that socket.
        public void ForgetRoutes()
        {
            lock (RouteLock) Routes.Clear();
        }

        /// Forget every route and drop every socket.
        public void ResetRoutes()
        {
            lock (RouteLock) Routes.Clear();
            lock (LiveLock)
            {
                foreach (var l in Live.Values) l.Dispose();
                Live.Clear();
            }
            lock (Outboxes) Outboxes.Clear();
            lock (FastRoutes) FastRoutes.Clear();
            SelfPortValue = 0;
            Current = null;
        }

        public NetBus Start(string self, int port, string key, Action<string, string> onMessage) => NetBus.StartIn(this, self, port, key, onMessage);
        public bool Send(string to, string from, string text) => NetBus.SendIn(this, to, from, text);
        public void SendQueued(string to, string from, string text, Action failed) => NetBus.SendQueuedIn(this, to, from, text, failed);
        public bool SendFast(string to, string from, string text) => NetBus.SendFastIn(this, to, from, text);
    }

    /// One open socket to a peer, in either direction: a connection we dialled, or one that dialled us.
    /// Both are the same thing once the first authenticated frame names who is on the other end.
    internal sealed class Conn : IDisposable
    {
        public required TcpClient Client;
        public required NetworkStream Stream;
        public readonly object WriteLock = new();
        public volatile bool Alive = true;
        /// A connection we dialled: the key of the route we dialled with, which the peer answers in. Null for one
        /// that dialled us, which speaks our listening key. So a program can talk to a peer whose key is not its own
        /// (a matchmaker to a game server) and still read the answers.
        public string? Key;

        public void Dispose()
        {
            Alive = false;
            try { Stream.Dispose(); } catch { }
            try { Client.Close(); } catch { }
        }
    }

    private readonly Scope _scope;
    private readonly string _self;
    private readonly string _key;
    private readonly Action<string, string> _onMessage;
    private TcpListener? _listener;
    private UdpClient? _udp;
    private volatile bool _running;

    /// Recently accepted nonces, bounded and FIFO-evicted: only one Skew window ever needs remembering,
    /// and an unbounded set reachable by anyone holding the key would itself be the denial-of-service.
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private readonly Queue<string> _seenOrder = new();
    private const int SeenCap = 4096;

    private NetBus(Scope scope, string self, string key, Action<string, string> onMessage)
    {
        _scope = scope; _self = self; _key = key; _onMessage = onMessage;
    }

    /// Test/host seam: when set, receives (to, from, text) instead of touching a socket.
    public static Func<string, string, string, bool>? Hook;

    // The process's shared network (Scope.Shared), as these were before each game had its own.
    public static int SelfPort => Scope.Shared.SelfPort;
    public static bool Link(string name, string at, string key) => Scope.Shared.Link(name, at, key);
    public static bool IsRemote(string name) => Scope.Shared.IsRemote(name);
    public static void ForgetRoutes() => Scope.Shared.ForgetRoutes();
    /// Forget every route and drop every socket of the shared network. Tests share one process.
    public static void ResetRoutes() => Scope.Shared.ResetRoutes();
    public static NetBus Start(string self, int port, string key, Action<string, string> onMessage) => StartIn(Scope.Shared, self, port, key, onMessage);
    public static bool SendFast(string to, string from, string text) => SendFastIn(Scope.Shared, to, from, text);
    public static bool Send(string to, string from, string text) => SendIn(Scope.Shared, to, from, text);
    public static void SendQueued(string to, string from, string text, Action failed) => SendQueuedIn(Scope.Shared, to, from, text, failed);

    /// Remember where an authenticated peer can be DIALLED, when it says it listens somewhere. Only ever
    /// called for a frame whose MAC verified, so a stranger cannot rewrite someone else's route.
    ///
    /// This is now a fallback rather than the mechanism: the live socket is tried first, so a peer that
    /// advertises a port it cannot actually receive on (anything behind NAT) still works.
    private void LearnRoute(string from, IPAddress remote, int advertisedPort)
    {
        if (advertisedPort is <= 0 or > 65535) return;   // the peer does not listen; it can only send
        lock (_scope.RouteLock)
        {
            if (_scope.Routes.TryGetValue(from, out var existing) &&
                existing.Port == advertisedPort &&
                string.Equals(existing.Host, remote.ToString(), StringComparison.Ordinal)) return;
            // A peer we linked to keeps the key we linked with: it is the same peer, at a new address.
            _scope.Routes[from] = new Route(remote.ToString(), advertisedPort, existing?.Key ?? _key);
        }
    }

    /// Begin accepting peers on <paramref name="port"/>, for the network <paramref name="scope"/>. Each
    /// authenticated message invokes <paramref name="onMessage"/>(from, text) on that connection's reader thread.
    internal static NetBus StartIn(Scope scope, string self, int port, string key, Action<string, string> onMessage)
    {
        var bus = new NetBus(scope, self, key, onMessage) { _running = true };
        bus._listener = new TcpListener(IPAddress.Any, port);
        bus._listener.Start();
        // Port 0 lets the OS choose; report what it actually bound.
        scope.SelfPortValue = (bus._listener.LocalEndpoint as IPEndPoint)?.Port ?? port;
        scope.Current = bus;
        new Thread(bus.AcceptLoop) { IsBackground = true, Name = "vein-net-" + self }.Start();

        // Fast frames arrive on the SAME port number, over UDP (a separate port space, so it is normally
        // free). If it is not, this program simply has no fast channel: every fast send to it falls back to
        // TCP at the sender, which cannot tell the difference.
        try
        {
            bus._udp = new UdpClient(new IPEndPoint(IPAddress.Any, scope.SelfPortValue));
            // Windows reports an earlier datagram's "port unreachable" as an exception on the NEXT receive;
            // a peer that went away must not stop this listener hearing everyone else.
            if (OperatingSystem.IsWindows()) bus._udp.Client.IOControl(-1744830452 /* SIO_UDP_CONNRESET */, new byte[] { 0 }, null);
            new Thread(bus.FastLoop) { IsBackground = true, Name = "vein-net-fast-" + self }.Start();
        }
        catch (SocketException) { bus._udp = null; }
        return bus;
    }

    /// Serve fast frames until stopped: each datagram that decrypts, is fresh and is new is delivered, and
    /// teaches us where to send that peer's fast replies.
    private void FastLoop()
    {
        var udp = _udp!;
        while (_running)
        {
            try
            {
                var remote = new IPEndPoint(IPAddress.Any, 0);
                var data = udp.Receive(ref remote);
                if (Open(data, _key) is not { } frame) continue;
                if (!Verify(frame.Parts, frame.Nonce, remote.Address, FastMagic, out string from, out string body)) continue;
                lock (_scope.FastRoutes) _scope.FastRoutes[from] = remote;
                if (_running) _onMessage(from, body.TrimEnd('\r', '\n'));
            }
            catch when (_running) { /* one bad datagram is not the end of the channel */ }
            catch { break; }
        }
    }

    /// Send one FAST frame: a single datagram, no retry, no order, no report when it is lost — for a line
    /// that the next one replaces (where a ship is now). False when it cannot go fast — no fast channel
    /// here, no address for the peer, or too long a line — and the caller sends it reliably instead.
    ///
    /// The address is the one the peer's own fast frames came from, else the route it was linked at. So
    /// the side that dialled (a client) speaks first and the side that listens (a host) answers to where
    /// that came from, which is the shape NAT allows — the TCP story again.
    internal static bool SendFastIn(Scope scope, string to, string from, string text)
    {
        if (Hook is not null) return Hook(to, from, text);
        var bus = scope.Current;
        if (bus?._udp is not { } udp) return false;

        IPEndPoint? at;
        lock (scope.FastRoutes) scope.FastRoutes.TryGetValue(to, out at);
        string key = bus._key;
        Route? route;
        lock (scope.RouteLock) scope.Routes.TryGetValue(to, out route);
        if (route is not null) key = route.Key;
        if (at is null)
        {
            if (route is null || Resolve(route.Host) is not { } ip) return false;
            at = new IPEndPoint(ip, route.Port);
        }

        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var datagram = Seal(string.Join('\n', FastMagic, from, scope.SelfPortValue.ToString(), ts.ToString(), text), key);
        if (datagram.Length > MaxDatagram) return false;
        try { udp.Send(datagram, datagram.Length, at); return true; }
        catch (SocketException) { return false; }
        catch (ObjectDisposedException) { return false; }
    }

    /// An address for a route's host: a literal as it is, a name looked up once (the first fast send).
    private static IPAddress? Resolve(string host)
    {
        if (IPAddress.TryParse(host, out var ip)) return ip;
        try { return Dns.GetHostAddresses(host).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork); }
        catch (SocketException) { return null; }
    }

    private void AcceptLoop()
    {
        while (_running)
        {
            try
            {
                var client = _listener!.AcceptTcpClient();
                client.NoDelay = true;   // a line goes when it is written, not when Nagle has gathered more
                var link = new Conn { Client = client, Stream = client.GetStream() };
                // The connection STAYS OPEN and is served for its lifetime, so whoever dialled in can be
                // answered down the same socket. That is the whole NAT story.
                new Thread(() => ReadLoop(link)) { IsBackground = true, Name = "vein-net-conn" }.Start();
            }
            catch when (_running) { /* a failed accept just re-arms the loop */ }
            catch { break; }
        }
    }

    /// Serve one connection until it dies: every frame that authenticates is delivered, and the first one
    /// tells us who is on the other end so replies can be routed back down this socket.
    private void ReadLoop(Conn link)
    {
        string? peer = null;
        try
        {
            while (_running && link.Alive)
            {
                var frame = ReadFrame(link.Stream, link.Key ?? _key);
                if (frame is null) break;                       // clean close, bad length, or wrong key

                var remote = (link.Client.Client.RemoteEndPoint as IPEndPoint)?.Address ?? IPAddress.None;
                if (!Verify(frame.Value.Parts, frame.Value.Nonce, remote, Magic, out string from, out string body)) continue;

                if (peer is null)
                {
                    peer = from;
                    lock (_scope.LiveLock)
                    {
                        // A second connection from the same identity replaces the first: a peer that
                        // reconnected is the same peer, and holding the stale socket would send its
                        // replies into a closed pipe.
                        if (_scope.Live.TryGetValue(peer, out var old) && !ReferenceEquals(old, link)) old.Dispose();
                        _scope.Live[peer] = link;
                    }
                }

                if (_running) _onMessage(from, body.TrimEnd('\r', '\n'));
            }
        }
        catch { /* a dropped or malformed connection is not an error the program should see */ }
        finally
        {
            link.Dispose();
            if (peer is not null)
                lock (_scope.LiveLock) { if (_scope.Live.TryGetValue(peer, out var cur) && ReferenceEquals(cur, link)) _scope.Live.Remove(peer); }
        }
    }

    /// Check a decrypted frame's shape, freshness and novelty. Authenticity is already established: the
    /// bytes only became readable because GCM verified its tag, so anything reaching here was written by
    /// someone holding the key.
    ///
    /// What decryption does NOT cover is replay — a captured frame is still a valid frame — so the
    /// timestamp window and the nonce cache stay.
    private bool Verify(string[] frame, string nonce, IPAddress remote, string magic, out string from, out string body)
    {
        from = ""; body = "";
        if (frame.Length < 5 || frame[0] != magic) return false;

        from = frame[1];
        if (!int.TryParse(frame[2], out int peerPort) || !long.TryParse(frame[3], out long ts)) return false;
        body = frame[4];

        var age = DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(ts);
        if (age > Skew || age < -Skew) return false;

        if (!RememberNonce(nonce)) return false;   // already used inside this window — a replay

        LearnRoute(from, remote, peerPort);
        return true;
    }

    private bool RememberNonce(string nonce)
    {
        lock (_seen)
        {
            if (!_seen.Add(nonce)) return false;
            _seenOrder.Enqueue(nonce);
            while (_seenOrder.Count > SeenCap) _seen.Remove(_seenOrder.Dequeue());
            return true;
        }
    }

    /// Send one message to <paramref name="to"/>. Best-effort in exactly the sense ConsoleBus.Send is:
    /// an unreachable peer returns false so the caller can raise @Undelivered rather than throwing into
    /// the event loop.
    ///
    /// The live socket is tried FIRST and the route only as a fallback. That ordering is the fix: a peer
    /// behind NAT has no dialable address, and the connection it opened is the only way back to it.
    internal static bool SendIn(Scope scope, string to, string from, string text)
    {
        if (Hook is not null) return Hook(to, from, text);

        Conn? link;
        lock (scope.LiveLock) scope.Live.TryGetValue(to, out link);
        if (link is { Alive: true } && TryWrite(scope, link, from, text)) return true;

        // No live socket (or it just died). Dial, if we were told where — and KEEP the connection, both
        // so later messages reuse it and so the peer can answer down it.
        Route route;
        lock (scope.RouteLock) { if (!scope.Routes.TryGetValue(to, out var r)) return false; route = r; }

        try
        {
            var client = new TcpClient { NoDelay = true };
            if (!client.ConnectAsync(route.Host, route.Port).Wait(TimeSpan.FromSeconds(5))) { client.Dispose(); return false; }
            var fresh = new Conn { Client = client, Stream = client.GetStream(), Key = route.Key };

            lock (scope.LiveLock)
            {
                if (scope.Live.TryGetValue(to, out var old) && !ReferenceEquals(old, fresh)) old.Dispose();
                scope.Live[to] = fresh;
            }

            // Serve the new connection too, so replies arrive. Without this a client could speak and
            // never hear — which is exactly the bug this whole rewrite exists to fix.
            var bus = scope.Current;
            if (bus is not null)
                new Thread(() => bus.ReadLoop(fresh)) { IsBackground = true, Name = "vein-net-dial" }.Start();

            return TryWrite(scope, fresh, from, text, route.Key);
        }
        catch { return false; }
    }

    /// Frames waiting for a peer that has no live socket, sent in order by one background thread per peer.
    /// `DownUntil` is the back-off after a dial failed: until then a send to it fails at once.
    internal sealed class Outbox
    {
        public readonly Queue<(string From, string Text, Action Failed)> Items = new();
        public bool Draining;
        public DateTime DownUntil;
        public TimeSpan Backoff;
    }

    private const int OutboxCap = 1000;
    private static readonly TimeSpan BackoffFirst = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan BackoffMax = TimeSpan.FromSeconds(8);

    /// <see cref="Send"/> without blocking the caller. A live socket is written at once; otherwise the frame
    /// is queued and a background thread dials. <paramref name="failed"/> runs — on whatever thread found
    /// out — when the frame cannot be delivered, so the caller can raise @Undelivered from its own loop.
    ///
    /// WHY: `Send` dials inline with a 5-second timeout, and the interpreter calls it from its event loop.
    /// A refused connection takes ~2 s on Windows and a dropped one the whole 5 s, so a server that keeps
    /// talking to a dead neighbour — a mesh advertises to every neighbour every second — spent nearly all
    /// its time waiting, and answered its own users many seconds late. Queued, the wait is the worker's.
    ///
    /// ORDER is kept per peer: while frames for a peer are queued, a new one queues behind them even if a
    /// socket has appeared meanwhile. A peer that refused is not dialled again for a back-off (1 s, doubling
    /// to 8 s) and sends to it fail at once; a socket the peer opens to us ends that, since a live socket is
    /// always tried first.
    internal static void SendQueuedIn(Scope scope, string to, string from, string text, Action failed)
    {
        if (Hook is not null) { if (!Hook(to, from, text)) failed(); return; }

        Outbox box;
        lock (scope.Outboxes) { if (!scope.Outboxes.TryGetValue(to, out box!)) scope.Outboxes[to] = box = new Outbox(); }

        lock (box)
        {
            if (box.Items.Count == 0 && !box.Draining)
            {
                Conn? link;
                lock (scope.LiveLock) scope.Live.TryGetValue(to, out link);
                if (link is { Alive: true } && TryWrite(scope, link, from, text)) return;
                if (DateTime.UtcNow < box.DownUntil) { failed(); return; }
            }
            if (box.Items.Count >= OutboxCap) { failed(); return; }
            box.Items.Enqueue((from, text, failed));
            if (box.Draining) return;
            box.Draining = true;
        }
        new Thread(() => DrainOutbox(scope, to, box)) { IsBackground = true, Name = "vein-net-send" }.Start();
    }

    private static void DrainOutbox(Scope scope, string to, Outbox box)
    {
        while (true)
        {
            (string From, string Text, Action Failed) item;
            lock (box)
            {
                if (box.Items.Count == 0) { box.Draining = false; return; }
                item = box.Items.Dequeue();
            }

            if (SendIn(scope, to, item.From, item.Text))
            {
                lock (box) { box.Backoff = TimeSpan.Zero; box.DownUntil = default; }
                continue;
            }

            // Unreachable: this frame and every one queued behind it fail now (they would only wait the same
            // timeout each), and the peer is left alone for the back-off.
            var failures = new List<Action> { item.Failed };
            lock (box)
            {
                box.Backoff = box.Backoff == TimeSpan.Zero ? BackoffFirst
                    : TimeSpan.FromTicks(Math.Min(box.Backoff.Ticks * 2, BackoffMax.Ticks));
                box.DownUntil = DateTime.UtcNow + box.Backoff;
                while (box.Items.Count > 0) failures.Add(box.Items.Dequeue().Failed);
                box.Draining = false;
            }
            foreach (var f in failures) { try { f(); } catch { /* the run ended */ } }
            return;
        }
    }

    /// Write one frame, serialised per connection so two emits cannot interleave on the same socket.
    ///
    /// The whole payload — the claimed identity included — is encrypted, so the wire carries no readable
    /// text and no readable metadata beyond the length. GCM's tag authenticates it at the same time,
    /// which is why there is no separate MAC: a frame that decrypts is a frame written by someone holding
    /// the key, and one that does not simply fails to decrypt.
    private static bool TryWrite(Scope scope, Conn link, string from, string text, string? key = null)
    {
        key ??= KeyFor(scope, link);
        if (key is null) return false;

        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var sealedFrame = Seal(string.Join('\n', Magic, from, scope.SelfPortValue.ToString(), ts.ToString(), text), key);

        try
        {
            lock (link.WriteLock)
            {
                if (!link.Alive) return false;
                // Length-prefixed, because a persistent connection carries many frames and "read to the
                // end of the stream" only ever worked when the stream ended after one.
                Span<byte> header = stackalloc byte[4];
                BinaryPrimitives.WriteInt32BigEndian(header, sealedFrame.Length);
                link.Stream.Write(header);
                link.Stream.Write(sealedFrame);
                link.Stream.Flush();
            }
            return true;
        }
        catch { link.Dispose(); return false; }
    }

    /// nonce | tag | AES-256-GCM(payload) — one frame's bytes, the same for a TCP frame and a datagram.
    private static byte[] Seal(string payload, string key)
    {
        var plain = new UTF8Encoding(false).GetBytes(payload);
        var result = new byte[NonceSize + TagSize + plain.Length];
        var nonce = result.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using (var gcm = new AesGcm(KeyFrom(key), TagSize))
            gcm.Encrypt(nonce, plain, result.AsSpan(NonceSize + TagSize), result.AsSpan(NonceSize, TagSize));
        return result;
    }

    /// Seal's inverse: the payload's five parts and the nonce, or null when it does not authenticate.
    private static (string[] Parts, string Nonce)? Open(byte[] frame, string key)
    {
        if (frame.Length <= NonceSize + TagSize) return null;
        var nonce = frame.AsSpan(0, NonceSize);
        var tag = frame.AsSpan(NonceSize, TagSize);
        var cipher = frame.AsSpan(NonceSize + TagSize);
        var plain = new byte[cipher.Length];
        try
        {
            using var gcm = new AesGcm(KeyFrom(key), TagSize);
            gcm.Decrypt(nonce, cipher, tag, plain);
        }
        catch (CryptographicException) { return null; }   // wrong key, or tampered in flight

        return (new UTF8Encoding(false).GetString(plain).Split('\n', 5),
                Convert.ToBase64String(nonce));
    }

    /// The key to sign with on an existing connection: whatever route named this peer. A connection we
    /// accepted has no route of its own, so it falls back to the listener's key — which is the key that
    /// authenticated the peer in the first place.
    private static string? KeyFor(Scope scope, Conn link)
    {
        lock (scope.LiveLock)
            foreach (var (name, l) in scope.Live)
                if (ReferenceEquals(l, link))
                {
                    lock (scope.RouteLock) if (scope.Routes.TryGetValue(name, out var r)) return r.Key;
                    return scope.Current?._key;
                }
        return scope.Current?._key;
    }

    /// Read and decrypt one length-prefixed frame, or null when the connection ends or the frame does not
    /// authenticate. Splits into exactly 5 parts so a body containing newlines survives intact.
    ///
    /// Decryption IS the authentication check: AES-GCM verifies its tag before yielding any plaintext, so
    /// a frame from someone without the key throws here and is dropped. The nonce is returned alongside
    /// because it doubles as the replay-cache key — it is already unique per frame, so there is no reason
    /// to carry a second one.
    private static (string[] Parts, string Nonce)? ReadFrame(NetworkStream stream, string key)
    {
        var header = new byte[4];
        if (!ReadExactly(stream, header, 4)) return null;
        int length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length <= NonceSize + TagSize || length > MaxFrame) return null;

        var frame = new byte[length];
        if (!ReadExactly(stream, frame, length)) return null;
        return Open(frame, key);
    }

    private static bool ReadExactly(NetworkStream stream, byte[] buffer, int count)
    {
        int read = 0;
        while (read < count)
        {
            int n = stream.Read(buffer, read, count - read);
            if (n <= 0) return false;
            read += n;
        }
        return true;
    }

    /// Turn the human-typed shared secret into a real 256-bit key.
    ///
    /// A passphrase is not a key: "chat-secret" is short, low-entropy and structured, and handing it
    /// straight to AES would key the cipher with whatever bytes the user happened to type. HKDF spreads
    /// it across the full width with a domain-separating salt and info, so two protocols sharing a
    /// passphrase do not share a key.
    ///
    /// Cached, because deriving per frame would put a KDF on the hot path for no benefit — the input
    /// never changes during a run.
    private static readonly Dictionary<string, byte[]> Keys = new(StringComparer.Ordinal);

    private static byte[] KeyFrom(string psk)
    {
        lock (Keys)
        {
            if (Keys.TryGetValue(psk, out var cached)) return cached;
            var derived = HKDF.DeriveKey(
                HashAlgorithmName.SHA256,
                ikm: Encoding.UTF8.GetBytes(psk),
                outputLength: 32,
                salt: Encoding.UTF8.GetBytes("vein.net.frame.v2"),
                info: Encoding.UTF8.GetBytes("aes-256-gcm frame key"));
            return Keys[psk] = derived;
        }
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;
        try { _listener?.Stop(); } catch { }
        try { _udp?.Dispose(); } catch { }
        // This network's sockets only: another game's in the same process keep theirs.
        lock (_scope.LiveLock)
        {
            foreach (var l in _scope.Live.Values) l.Dispose();
            _scope.Live.Clear();
        }
        if (ReferenceEquals(_scope.Current, this)) _scope.Current = null;
    }

    public void Dispose() => Stop();
}
