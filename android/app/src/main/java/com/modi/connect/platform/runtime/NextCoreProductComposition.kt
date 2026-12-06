package com.modi.connect.platform.runtime

import android.content.Context
import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.plugins.IBusinessInstanceCommands
import com.modi.connect.peers.*
import com.modi.connect.sessions.*
import com.modi.connect.state.*
import com.modi.connect.runtime.*
import com.modi.connect.pluginhosting.PluginDataPlugin
import com.modi.connect.protocoladapter.ApprovedProtocolPlugin
import kotlinx.coroutines.*
import java.io.File

/** Trusted native composition, outside the generic kernel. C01 owns real Peer/Session roots;
 * remaining plugins are assembled in subsequent takeover slices before production adoption.
 * open performs profile I/O; the native startup owner must call it off the UI dispatcher. */
internal class NextCoreProductComposition private constructor(
    val state: NextCoreStateStore,
    profile: File,
    context: Context?,
    productDefinitions: List<HostPluginDefinition>,
    identity: ProtectedLocalIdentity?,
    identityProtection: com.modi.connect.platform.storage.AndroidIdentityProtection? = null,
) {
    val localPeer = PeerId.parse(state.getSnapshot().localPeer)
    val peers = PeerDirectory(StatePeerMemoryStore(state))
    val sessions = SessionRegistry(localPeer)
    val connections = ConnectionLeasePool(sessions)
    val admissionAuthority: ProductProtocolAdmissionAuthority? = if (identity == null) null else
        ProductProtocolAdmissionAuthority(
            state = state,
            identity = identity,
            monotonicClockUs = { android.os.SystemClock.elapsedRealtimeNanos() / 1_000 },
            protect = identityProtection?.let { it::protect },
            unprotect = identityProtection?.let { it::unprotect },
        )
    val protocol = if (admissionAuthority == null) ApprovedProtocolPlugin() else
        ApprovedProtocolPlugin(localPeer, admissionAuthority, {
            android.os.SystemClock.elapsedRealtimeNanos() / 1_000
        }, java.time.Instant::now, { transports.getProviders() })
    val transports: TransportRuntime = TransportRuntime { host.isCurrentPlugin(it) }
    val sessionControl: SessionDirectoryPlugin = SessionDirectoryPlugin(sessions, connections, protocol,
        { host.snapshots.single { it.id.value == "core.protocol" && it.state == PluginRuntimeState.Initialized }.instanceId },
        { binding -> plugins?.companionExchange?.closeRoute(binding); plugins?.companions?.revokeBinding(binding); Unit },
        { session, resources -> session.publishLocalCapabilities(host::getPublishedCapabilities, resources); session.getCompanionSession()?.let { plugins?.companionExchange?.attach(session.getSnapshot().binding, it, resources) }; Unit })
    val connectionControl: ConfirmedConnectionDispatcher = ConfirmedConnectionDispatcher(peers, transports, connections, sessionControl, protocol, confirmInvitation = peers::confirmInvitationTarget) { host.isCurrentPlugin(it) }
    val businessChannels = BusinessChannelServicesPlugin({ host.isCurrentPlugin(it) }, ::authorizeBusinessChannel, transports::getProviders)
    private fun authorizeBusinessChannel(owner: com.modi.connect.core.plugins.PluginInstanceId, purpose: com.modi.connect.core.plugins.CapabilityId, session: com.modi.connect.core.protocols.ProtocolSessionSnapshot): Boolean {
        val identity = host.snapshots.singleOrNull { it.instanceId == owner && it.state == PluginRuntimeState.Initialized } ?: return false
        val manifest = host.declarations.singleOrNull { it.id == identity.id } ?: return false
        return purpose in manifest.providedCapabilities && manifest.remoteRequirements.filterNotNull().all { requirement ->
            session.peerCapabilities.count { it.capabilityId == requirement.capabilityId && com.modi.connect.runtime.PluginVersionRange.matches(requirement.contractRange, it.contractVersion) } == 1
        }
    }
    val audioRoot = com.modi.connect.plugins.audio.AudioPlugin()
    val audioCapture: AndroidCaptureOwnerPlugin = AndroidCaptureOwnerPlugin(context, { audioClient })
    val audioPlatform = com.modi.connect.audio.platform.AndroidAudioServicesPlugin(audioCapture::createSource)
    val audioClient: ProductBusinessPlugin = ProductBusinessPlugin({ host }, businessChannels, com.modi.connect.plugins.audio.AudioPlugin.declaration.id,
        prepareNative = audioCapture::prepare, prepareIntent = audioCapture::register)
    val businessInstances: IBusinessInstanceCommands = BusinessInstancesPlugin({ host }, sessionControl, businessChannels) { it == com.modi.connect.plugins.audio.AudioPlugin.declaration.id }
    private val peerConnectionsOwner = PeerConnectionsPlugin { this }
    val peerConnections: com.modi.connect.core.peers.IPeerConnectionCommands = peerConnectionsOwner
    val pairingAdmission: com.modi.connect.core.peers.IPairingAdmissionCommands = peerConnectionsOwner.createBorrowedPairingAdmission()
    private val identityCrypto = if (context != null && com.modi.connect.BuildConfig.PROTOCOL_INTEGRATION) {
        ApprovedProtocolPlugin.getIntegrationIdentityCrypto()
    } else null
    val trust: TrustDomainService = TrustDomainService(
        store = state,
        protocolSessions = sessionControl::getProtocolSessions,
        sessionTopology = sessions::getSnapshot,
        peerDirectory = peers::getSnapshot,
        derivePublicKey = identityCrypto?.publicKey,
        signWithSeed = identityCrypto?.sign,
    )
    val trustControl: TrustCorePlugin = TrustCorePlugin(trust)
    val trustDirectory: com.modi.connect.core.trust.ITrustDomainDirectory = trust.createDirectoryView()
    val trustRecovery: com.modi.connect.core.trust.ITrustRecoveryCommands = trust.createBorrowedRecoveryCommands()
    val discovery = PeerDiscoveryPlugin(peers, transports::getDiscoveryProviders, transports::discover)
    val nativeLan = context?.let { com.modi.connect.transports.lan.android.AndroidLanTransportPlugin(it, "0.0.0.0", 0, "MoDi-" + localPeer.value.take(8)) }
    val nativeUsb = context?.let { com.modi.connect.transports.usb.UsbTransportPlugin(0) }
    val nativeBluetooth = context?.let { com.modi.connect.transports.bluetooth.BluetoothTransportPlugin(
        com.modi.connect.transports.bluetooth.BluetoothConnector(com.modi.connect.transports.bluetooth.android.AndroidBluetoothSocketFactory(it))) }
    val nativeP2p = context?.let { com.modi.connect.transports.p2p.android.AndroidP2pTransportPlugin(it) }
    val host: PluginRuntimeHost = PluginRuntimeHost(listOf(
        HostPluginDefinition(BusinessChannelServicesPlugin.declaration, { businessChannels }),
        HostPluginDefinition(BusinessInstancesPlugin.declaration, { businessInstances as BusinessInstancesPlugin }),
        HostPluginDefinition(PeerConnectionsPlugin.declaration, { peerConnectionsOwner }),
        HostPluginDefinition(TrustCorePlugin.declaration, { trustControl }),
        HostPluginDefinition(com.modi.connect.audio.platform.AndroidAudioServicesPlugin.declaration, { audioPlatform }),
        HostPluginDefinition(AndroidCaptureOwnerPlugin.declaration, { audioCapture }),
        HostPluginDefinition(ProductBusinessPlugin.declaration(com.modi.connect.plugins.audio.AudioPlugin.declaration.id, listOf(AndroidCaptureOwnerPlugin.declaration.id)), { audioClient }),
        HostPluginDefinition(com.modi.connect.plugins.audio.AudioPlugin.declaration, { audioRoot }),
        HostPluginDefinition(PeerDiscoveryPlugin.declaration, { discovery }),
        HostPluginDefinition(ConfirmedConnectionDispatcher.declaration, { connectionControl }),
        HostPluginDefinition(TransportRuntime.declaration, { transports }),
        HostPluginDefinition(PeerDirectoryPlugin.declaration, { PeerDirectoryPlugin(peers) }),
        HostPluginDefinition(ApprovedProtocolPlugin.declaration, { protocol }),
        HostPluginDefinition(SessionDirectoryPlugin.declaration, { sessionControl }),
        HostPluginDefinition(PluginDataPlugin.declaration, { PluginDataPlugin { id ->
            if (host.snapshots.any { it.id == id && it.protectedCore }) File(profile, "nextcore2/builtin-data/${id.value}")
            else File(profile, "nextcore2/plugins/data/${id.value}")
        } }),
    ) + listOfNotNull(nativeLan?.let { lan ->
        val declaration = com.modi.connect.transports.lan.LanTransportPlugin.declaration
        HostPluginDefinition(declaration, { lan }, attachNative = { plugin, resources -> transports.attach(declaration, plugin, resources) })
    }, nativeUsb?.let { usb ->
        val declaration = com.modi.connect.transports.usb.UsbTransportPlugin.declaration
        HostPluginDefinition(declaration, { usb }, attachNative = { plugin, resources -> transports.attach(declaration, plugin, resources) })
    }, nativeBluetooth?.let { bluetooth ->
        val declaration = com.modi.connect.transports.bluetooth.BluetoothTransportPlugin.declaration
        HostPluginDefinition(declaration, { bluetooth }, attachNative = { plugin, resources -> transports.attach(declaration, plugin, resources) })
    }, nativeP2p?.let { p2p ->
        val declaration = com.modi.connect.transports.p2p.P2pTransportPlugin.declaration
        HostPluginDefinition(declaration, { p2p }, attachNative = { plugin, resources -> transports.attach(declaration, plugin, resources) })
    }) + productDefinitions)
    private val gate = Any()
    private val plugins = context?.let { AndroidPluginBackend(it, profile, host, protocol, transports) }
    val pluginImports get() = checkNotNull(plugins) { "Native Context is required for DEX management" }.imports
    val pluginManagement get() = checkNotNull(plugins) { "Native Context is required for DEX management" }
    val pluginCompanions: com.modi.connect.core.plugins.IPluginCompanionCommands
        get() = checkNotNull(plugins) { "Native Context is required for DEX management" }.companions
    val pluginCompanionControl get() = checkNotNull(plugins) { "Native Context is required for DEX management" }.companions
    val pluginCompanionExchange get() = checkNotNull(plugins) { "Native Context is required for peer management" }.companionExchange
    private var initialization: Deferred<Unit>? = null
    private var shutdown: Deferred<Unit>? = null
    suspend fun initialize() {
        val task = synchronized(gate) {
            check(shutdown == null) { "Product is closing" }
            initialization ?: run {
                val root = SupervisorJob()
                CoroutineScope(root + Dispatchers.IO).async(start = CoroutineStart.LAZY) {
                    try { if (plugins == null) host.initialize() else plugins.restoreAndInitialize() }
                    finally { root.complete() }
                }.also { initialization = it }
            }
        }
        task.start(); task.await()
    }
    suspend fun shutdown() {
        val task = synchronized(gate) {
            shutdown ?: run {
                val root = SupervisorJob()
                CoroutineScope(root + Dispatchers.Default).async(start = CoroutineStart.LAZY) {
                    try {
                        // Start host cancellation before joining product bootstrap.
                        val hostStop = async { host.shutdown() }
                        hostStop.start()
                        plugins?.shutdown()
                        hostStop.await()
                        initialization?.let { try { it.start(); it.await() } catch (_: Exception) { /* Host retains failure. */ } }
                        // Failed cleanup keeps the profile lock; uncertain resources must not get another owner.
                        state.close()
                    } finally { root.complete() }
                }.also { shutdown = it }
            }
        }
        task.start(); task.await()
    }
    companion object {
        /** Headless core composition for JVM consumers; it cannot expose Android DEX management. */
        fun open(ownedProfileRoot: File, productDefinitions: List<HostPluginDefinition> = emptyList()): NextCoreProductComposition = openCore(ownedProfileRoot, null, productDefinitions)
        fun open(context: Context, ownedProfileRoot: File, productDefinitions: List<HostPluginDefinition> = emptyList()): NextCoreProductComposition {
            require(ownedProfileRoot.isAbsolute && !java.nio.file.Files.isSymbolicLink(ownedProfileRoot.toPath()))
            // Android's framework-owned /data/user/0 alias is resolved by the trusted native
            // entrypoint, before stricter no-link checks below the owned profile begin.
            return openCore(ownedProfileRoot.canonicalFile, context.applicationContext, productDefinitions)
        }
        private fun openCore(ownedProfileRoot: File, context: Context?, productDefinitions: List<HostPluginDefinition>): NextCoreProductComposition {
            val identity: ProtectedLocalIdentity?
            val identityProtection: com.modi.connect.platform.storage.AndroidIdentityProtection?
            val state = if (context != null && com.modi.connect.BuildConfig.PROTOCOL_INTEGRATION) {
                val crypto = ApprovedProtocolPlugin.getIntegrationIdentityCrypto()
                val protection = com.modi.connect.platform.storage.AndroidIdentityProtection()
                identityProtection = protection
                identity = ProtectedLocalIdentity(ownedProfileRoot, protection::protect, protection::unprotect,
                    crypto.publicKey, crypto.sign)
                NextCoreStateStore.openBound(ownedProfileRoot, identity, crypto.initialPeerId)
            } else {
                identity = null
                identityProtection = null
                NextCoreStateStore.open(ownedProfileRoot)
            }
            return try { NextCoreProductComposition(state, ownedProfileRoot, context, productDefinitions, identity, identityProtection) }
            catch (error: Throwable) { state.close(); throw error }
        }
    }
}
