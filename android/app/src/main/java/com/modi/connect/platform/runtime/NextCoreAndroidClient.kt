package com.modi.connect.platform.runtime

import android.content.Context
import com.modi.connect.ConnectionState
import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import com.modi.connect.sessions.ProtocolSessionOwner
import com.modi.connect.ui.contracts.*
import com.modi.connect.ui.model.*
import com.modi.connect.ui.runtime.LinkStartRequest
import com.modi.connect.ui.link.MoDiQrCode
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.*
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import java.net.URI
import java.util.UUID

/** Process-owned official sender policy. UI state is a projection, never transport/session authority.
 * Existing single-active UI is a product policy over the generic multi-instance plugin host. */
internal class NextCoreAndroidClient(private val context: Context?, private val core: () -> NextCoreProductComposition) : IPlugin, IClientUiBackend {
    companion object {
        val declaration = PluginManifest(PluginId.parse("builtin.client.android"), "modi.core", "0.1.0", "^0.1.21", roles = listOf(PluginRole.CoreService),
            packageDependencies = listOf(PackageDependency(PluginId.parse("core.connections"), "*"), PackageDependency(PluginId.parse("builtin.audio.client"), "*")))
        private fun provider(choice: LinkChoice) = TransportProviderId.parse(when(choice) { LinkChoice.HOME -> "transport.lan"; LinkChoice.UNIVERSAL -> "transport.p2p"; LinkChoice.BLUETOOTH -> "transport.bluetooth"; LinkChoice.USB -> "transport.usb" })
        private fun route(value: Int) = when(value) { 0 -> 1; 1 -> 3; 2 -> 2; 3 -> 4; else -> error("Unknown audio route") }
    }
    private val gate = Any(); private val commands = Mutex()
    private var resources: IResourceScope? = null; private var owner: PluginInstanceId? = null
    private var closing = false; private val jobs = mutableSetOf<Job>(); private var watcher: IOwnedWork? = null; private var commandPump: IOwnedWork? = null
    private val queued = kotlinx.coroutines.channels.Channel<suspend () -> Unit>(32)
    private val calls = mutableSetOf<IChildResourceScope>()
    private var generation = 1L; private var selected = LinkChoice.HOME; private var selectedRoute = 0
    private var confirmation: UUID? = null; private var session: ProtocolSessionOwner? = null
    private var prepared: BusinessInstanceRequest? = null; private var permissionAccepted = false
    private var failure: String? = null; private var requesting = false
    private val states = MutableStateFlow(AudioUiState(statusMessage = "正在启动墨堤"))
    override val audioStates = states.asStateFlow()
    private val catalog = MutableStateFlow(PluginCatalogUiState())
    override val pluginCatalog = object : IPluginCatalogView { override val snapshots = catalog.asStateFlow() }
    override val pluginImports get() = context?.let { core().pluginImports }
    override val pluginCommands get() = context?.let { core().pluginManagement }
    override val hasMediaProjection get() = synchronized(gate) { permissionAccepted && prepared?.let { core().audioClient.isCurrentPrepared(it) } == true }
    override val batteryOptimizationIgnored get() = context?.let { (it.getSystemService(Context.POWER_SERVICE) as android.os.PowerManager).isIgnoringBatteryOptimizations(it.packageName) } ?: false
    override val muteRecoveryPending get() = false // Only NextCore-owned capture recovery may populate this; no old-runtime state is imported.
    override suspend fun initialize(context: IPluginContext) {
        owner = context.instanceId; resources = context.resources; context.resources.defer { release() }
        publish()
        commandPump = context.resources.launch {
            for (command in queued) {
                try { owned(command) } catch (cancelled: CancellationException) { currentCoroutineContext().ensureActive() }
                catch (error: Exception) { reportError(errorMessage(error)) }
            }
        }
        watcher = context.resources.launch {
            while (currentCoroutineContext().isActive) { delay(250); publish() }
        }
        this.context?.let {
            context.resources.launch { core().pluginManagement.snapshots.collect { value ->
                catalog.value = PluginCatalogUiState(value.entries.map { entry -> PluginEntryUiState(entry.id, entry.id, entry.lifecycle, entry.protectedCore, entry.pendingRestart, errorCode = entry.errorCode,
                    safety = entry.review?.let { review -> PluginSafetyUiState(PluginRiskReviewStatus.valueOf(when(review.status) {
                        PluginReviewDisposition.NotReviewed -> "NOT_REVIEWED"; PluginReviewDisposition.NoKnownRisk -> "NO_KNOWN_RISK";
                        PluginReviewDisposition.RiskDetected -> "RISK_DETECTED"; PluginReviewDisposition.Rejected -> "REJECTED"; PluginReviewDisposition.Incomplete -> "INCOMPLETE"
                    }), review.coverage, review.ruleVersion, review.findings, PluginIsolationSupport.SUPPORTED, PluginIsolationSupport.SUPPORTED, PluginIsolationSupport.NOT_PROVIDED) }) }, value.managementAvailable, "插件风险审查不等于恶意代码安全隔离")
            } }
        }
    }
    private suspend fun <T> owned(action: suspend () -> T): T {
        val result = CompletableDeferred<T>()
        val call = synchronized(gate) { check(!closing); checkNotNull(resources).createChild().also { calls.add(it) } }
        val work = call.resources.launch {
            val job = currentCoroutineContext().job
            synchronized(gate) { jobs.add(job) }
            try { commands.withLock { check(!closing); result.complete(action()) } }
            catch (error: Throwable) { result.completeExceptionally(error) }
            finally { synchronized(gate) { jobs.remove(job) } }
        }
        try {
            try { work.awaitCompletion(); return result.await() }
            catch (cancelled: CancellationException) { work.requestCancel(); throw cancelled }
        } finally {
            withContext(NonCancellable) { call.release() }
            synchronized(gate) { calls.remove(call) }
        }
    }
    private fun action(body: suspend () -> Unit) {
        if (synchronized(gate) { closing }) return
        if (queued.trySend(body).isFailure) reportError("操作队列已满，请稍后重试")
    }
    private fun errorMessage(error: Throwable) = if (error is ProtocolCapabilityUnavailableException) "当前协议尚不支持NextCore连接" else "操作失败：${error.javaClass.simpleName}"
    override fun currentStartRequest() = synchronized(gate) { LinkStartRequest(selected, generation) }
    override suspend fun selectLink(choice: LinkChoice): LinkStartRequest? = owned {
        if (choice != selected) { stopOwned(); session = null; confirmation = null; selected = choice; generation++; failure = null }
        publish(); null
    }
    override suspend fun selectLanDevice(device: LanDeviceUiModel): LinkStartRequest? = owned {
        val observation = core().peers.getSnapshot().observations.singleOrNull { item ->
            item.provider.value == "transport.lan" && runCatching { URI(item.endpoint.value) }.getOrNull()?.let { it.host == device.host && it.port == device.port } == true
        } ?: error("目标设备已离开发现列表")
        stopOwned(); session = null; selected = LinkChoice.HOME; generation++; confirmation = core().peers.confirmTarget(checkNotNull(owner), observation.id)
        failure = null; publish(); currentStartRequest()
    }
    override suspend fun applyP2pPair(qr: MoDiQrCode) { reportError("旧版连接码不兼容NextCore，请使用新连接邀请") }
    override suspend fun applyInvitation(presentation: String) {
        try { owned {
            val parsed = core().connectionControl.readInvitation(checkNotNull(owner), presentation)
            val endpoint = parsed.endpoints.firstOrNull { it.provider == provider(selected) }
                ?: parsed.endpoints.firstOrNull { it.provider.value == "transport.lan" }
                ?: parsed.endpoints.firstOrNull() ?: error("邀请没有可用端点")
            val confirmed = core().connectionControl.confirmInvitation(checkNotNull(owner), presentation, endpoint)
            stopOwned(); session = null; confirmation = confirmed; generation++
            selected = LinkChoice.entries.singleOrNull { provider(it) == endpoint.provider } ?: selected
            failure = null; publish()
        } } catch (cancelled: CancellationException) { throw cancelled } catch (error: Exception) { reportError(errorMessage(error)) }
    }
    override suspend fun prepareStart(request: LinkStartRequest): Boolean = try { owned {
        check(request == currentStartRequest()) { "Start intent changed" }
        if (prepared != null && core().audioClient.isCurrentPrepared(prepared!!)) {
            if (core().audioCapture.selectedRoute == route(selectedRoute)) return@owned true
            core().audioClient.stop(); prepared = null; permissionAccepted = false
        }
        core().audioCapture.selectRoute(route(selectedRoute))
        var current = session
        if (current == null || current.getSnapshot().phase != ProtocolSessionPhase.Authenticated) {
            val target = confirmation ?: error("请明确选择目标设备或扫描连接邀请")
            current = core().connectionControl.connect(checkNotNull(owner), target); session = current
            core().peers.rememberPeer(current.getSnapshot().binding.expectedPeer, null)
        }
        prepared = core().audioClient.prepare(current); permissionAccepted = false; failure = null; publish(); true
    } } catch (cancelled: CancellationException) { throw cancelled } catch (error: Exception) { reportError(errorMessage(error)); false }
    fun preparedRequest(target: LinkStartRequest): BusinessInstanceRequest = synchronized(gate) {
        check(target == currentStartRequest()); checkNotNull(prepared).also { check(core().audioClient.isCurrentPrepared(it)) }
    }
    fun createProjectionRequest(request: BusinessInstanceRequest): com.modi.connect.audio.platform.ProjectionPermissionRequest {
        check(prepared == request && core().audioClient.isCurrentPrepared(request)); return core().audioCapture.createProjectionRequest(request)
    }
    fun acceptProjection(target: LinkStartRequest, request: BusinessInstanceRequest, permission: com.modi.connect.audio.platform.ProjectionPermissionRequest, resultCode: Int, data: android.content.Intent?) {
        check(preparedRequest(target) == request); core().audioCapture.acceptProjection(request, permission, resultCode, data)
        synchronized(gate) { permissionAccepted = true }
    }
    override fun setPermissionRequesting(requesting: Boolean) { this.requesting = requesting; publish() }
    override fun reportError(message: String) { failure = message; requesting = false; publish() }
    override fun cancelPermissionRequest(message: String) { action { core().audioClient.stop(); prepared = null; permissionAccepted = false; reportError(message) } }
    override fun selectPipeline(route: Int) {
        require(route in 0..3)
        selectedRoute = route; publish() // Desired configuration only. prepareStart performs awaited Stop -> Prepare.
    }
    fun cancelPreparedProjection(target: LinkStartRequest, request: BusinessInstanceRequest, message: String) {
        action {
            if (target == currentStartRequest() && prepared == request) {
                core().audioClient.stop(); prepared = null; permissionAccepted = false; reportError(message)
            }
        }
    }
    override fun requestStart(request: LinkStartRequest) { action {
        check(request == currentStartRequest()); val exact = checkNotNull(prepared) { "Prepare authenticated target before Start" }
        core().audioClient.startPrepared(exact); publish()
    } }
    override fun stopStreaming() { action { stopOwned(); generation++; publish() } }
    private suspend fun stopOwned() {
        core().audioClient.stop(); prepared = null; permissionAccepted = false; requesting = false
        // Audio Stop releases only its business/Channel binding. Core owns the shared Session lifetime.
    }
    override fun setStreamVolume(value: Float): Float { val changed = core().audioCapture.setVolume(value); publish(); return changed }
    override fun adjustStreamVolumeUp(): Boolean = prepared != null && run { setStreamVolume(core().audioCapture.selectedVolume + 1f/15); true }
    override fun adjustStreamVolumeDown(): Boolean = prepared != null && run { setStreamVolume(core().audioCapture.selectedVolume - 1f/15); true }
    override fun clearPairing(): String { action { stopOwned(); session = null; confirmation = null; generation++; publish() }; return "已请求清除当前连接目标" }
    override fun dismissKeepAliveGuide() { states.value = states.value.copy(showKeepAliveGuide = false) }
    override fun resetConfiguration(): String { action { stopOwned(); session = null; confirmation = null; selectedRoute = 0; core().audioCapture.selectRoute(1); core().audioCapture.setVolume(1f); generation++; publish() }; return "已请求重置墨堤配置" }
    override fun forceDisconnect() = clearPairing()
    override fun networkDiagnostics() = "已发现设备：${core().peers.getSnapshot().observations.size}；当前状态：${states.value.statusMessage}"
    override fun diagnosticsText() = "墨堤 / NextCore 2.0\n${networkDiagnostics()}\n协议制品：${core().protocol.getSnapshot().artifactVersion}"
    override fun audioConfigLabel() = "Opus"
    private fun publish() {
        val root = core(); val missing = root.protocol.getSnapshot().supportedFeatures.none { it.capabilityId.value == "protocol.sessions" }
        val metrics = prepared?.let(root.audioRoot::getMetrics)
        if (prepared != null && !root.audioClient.isCurrentPrepared(prepared!!)) { prepared = null; permissionAccepted = false }
        val authenticated = session?.getSnapshot()?.phase == ProtocolSessionPhase.Authenticated
        val status = failure ?: if (missing) "当前协议尚不支持NextCore连接；本地功能可用" else if (authenticated) "已连接" else "请选择目标设备或扫描连接邀请"
        val connection = if (failure != null) ConnectionState.ERROR else if (authenticated) if ((metrics?.sentPackets ?: 0) > 0) ConnectionState.STREAMING else ConnectionState.CONNECTED else ConnectionState.IDLE
        val devices = root.peers.getSnapshot().observations.filter { it.provider.value == "transport.lan" }.mapNotNull { observation ->
            runCatching { val uri = URI(observation.endpoint.value); if (uri.host == null || uri.port !in 1..65535) null else LanDeviceUiModel(observation.advertisedName ?: "附近电脑", uri.host, uri.port) }.getOrNull()
        }
        states.value = states.value.copy(selectedRoute = selectedRoute, streamVolume = root.audioCapture.selectedVolume,
            streamButtonState = if (requesting) StreamButtonState.PERMISSION_REQUESTING else connection.toStreamButtonState(), statusMessage = status,
            lanDevices = states.value.lanDevices.copy(discoveredDevices = devices),
            link = states.value.link.copy(selected = selected, active = if (authenticated) selected else null, connectionState = connection, hasP2pPairing = confirmation != null, statusMessage = status))
    }
    override suspend fun release() {
        val active = synchronized(gate) { closing = true; jobs.toList() }
        queued.cancel(); commandPump?.requestCancel(); watcher?.requestCancel(); active.forEach { it.cancel() }; active.joinAll()
        val pending = synchronized(gate) { calls.toList() }; for (call in pending) call.release()
        commandPump?.let { try { it.awaitCompletion() } catch (_: CancellationException) { } }
        commands.withLock { stopOwned() }
        watcher?.let { try { it.awaitCompletion() } catch (_: CancellationException) { } }
    }
}
