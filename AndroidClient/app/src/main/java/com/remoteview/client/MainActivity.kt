package com.remoteview.client

import android.app.Activity
import android.app.AlertDialog
import android.graphics.Bitmap
import android.content.Context
import android.content.pm.ActivityInfo
import android.content.res.Configuration
import android.graphics.Color
import android.graphics.SurfaceTexture
import android.hardware.display.DisplayManager
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.view.Display
import android.view.Gravity
import android.view.MotionEvent
import android.view.Surface
import android.view.TextureView
import android.view.View
import android.view.ViewConfiguration
import android.view.ViewParent
import android.view.WindowInsets
import android.view.WindowInsetsController
import android.view.WindowManager
import android.widget.ArrayAdapter
import android.widget.AdapterView
import android.widget.Button
import android.widget.EditText
import android.widget.FrameLayout
import android.widget.ImageButton
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ListView
import android.widget.SeekBar
import android.widget.Spinner
import android.widget.TextView
import android.widget.Toast
import java.util.Locale
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicLong
import kotlin.math.abs
import kotlin.math.roundToInt

class MainActivity : Activity() {
    private lateinit var hostListView: ListView
    private lateinit var statusView: TextView
    private lateinit var displayInfoView: TextView
    private lateinit var streamView: ImageView
    private lateinit var streamTextureView: TextureView
    private lateinit var menuPanel: LinearLayout
    private lateinit var menuToggle: ImageButton
    private lateinit var menuOpacity: SeekBar
    private lateinit var menuOpacityValue: TextView
    private lateinit var hostUi: LinearLayout
    private lateinit var connectedUi: LinearLayout
    private lateinit var manualAddButton: ImageButton
    private lateinit var disconnectButton: Button
    private lateinit var statsToggle: Button
    private lateinit var statsView: TextView
    private lateinit var streamQuality: SeekBar
    private lateinit var streamQualityValue: TextView
    private lateinit var bandwidthLimit: Spinner

    private val hosts = mutableListOf<HostInfo>()
    private val manualHosts = mutableSetOf<String>()
    private val hostLastSeen = mutableMapOf<String, Long>()
    private lateinit var hostAdapter: ArrayAdapter<HostInfo>
    private var discoveryReceiver: HostDiscoveryReceiver? = null
    private var streamReceiver: StreamReceiver? = null
    @Volatile
    private var connectedHost: HostInfo? = null

    private var displayWidth = 0
    private var displayHeight = 0
    private var refreshRate = 60
    private var densityDpi = 0
    private var streamQualitySetting = 65
    private var bandwidthLimitMbps = 0

    private val mainHandler = Handler(Looper.getMainLooper())
    private var dragStartRawX = 0f
    private var dragStartRawY = 0f
    private var dragStartLeft = 0
    private var dragStartTop = 0
    private var draggedMenuIcon = false
    private var touchSlop = 0

    private var statsVisible = false
    private var sessionStartedAt = 0L
    private var lastStatsUpdate = 0L
    private val framesReceived = AtomicInteger()
    private val bytesReceived = AtomicLong()
    private var lastFramesReceived = 0
    private var lastBytesReceived = 0L
    private val frameLock = Any()
    private var pendingBitmap: Bitmap? = null
    private var pendingHost: HostInfo? = null
    private var frameScheduled = false
    private var displayedBitmap: Bitmap? = null
    @Volatile
    private var videoSurface: Surface? = null
    private var h264VideoActive = false

    private val drawLatestFrameRunnable = Runnable { drawLatestFrame() }

    private val streamSettingsRunnable = Runnable {
        val host = connectedHost ?: return@Runnable
        val quality = streamQualitySetting
        val bandwidth = bandwidthLimitMbps
        Thread {
            try {
                ConnectionRequester.configureStream(host, quality, bandwidth)
            } catch (ex: Exception) {
                showError(ex)
            }
        }.start()
    }

    private val refreshRunnable = object : Runnable {
        override fun run() {
            refreshHosts()
            mainHandler.postDelayed(this, HOST_REFRESH_INTERVAL_MS)
        }
    }

    private val statsRunnable = object : Runnable {
        override fun run() {
            updateSessionStats()
            mainHandler.postDelayed(this, STATS_INTERVAL_MS)
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)

        hostListView = findViewById(R.id.host_list)
        statusView = findViewById(R.id.status)
        displayInfoView = findViewById(R.id.display_info)
        streamView = findViewById(R.id.stream_view)
        streamTextureView = findViewById(R.id.stream_texture)
        streamTextureView.surfaceTextureListener = object : TextureView.SurfaceTextureListener {
            override fun onSurfaceTextureAvailable(
                surfaceTexture: SurfaceTexture,
                width: Int,
                height: Int
            ) {
                videoSurface?.release()
                videoSurface = Surface(surfaceTexture)
            }

            override fun onSurfaceTextureSizeChanged(
                surfaceTexture: SurfaceTexture,
                width: Int,
                height: Int
            ) = Unit

            override fun onSurfaceTextureDestroyed(surfaceTexture: SurfaceTexture): Boolean {
                videoSurface?.release()
                videoSurface = null
                return true
            }

            override fun onSurfaceTextureUpdated(surfaceTexture: SurfaceTexture) = Unit
        }
        menuPanel = findViewById(R.id.menu_panel)
        menuToggle = findViewById(R.id.menu_toggle)
        menuOpacity = findViewById(R.id.menu_opacity)
        menuOpacityValue = findViewById(R.id.menu_opacity_value)
        hostUi = findViewById(R.id.host_ui)
        connectedUi = findViewById(R.id.connected_ui)
        manualAddButton = findViewById(R.id.manual_add)
        disconnectButton = findViewById(R.id.disconnect_button)
        statsToggle = findViewById(R.id.stats_toggle)
        statsView = findViewById(R.id.stats_view)
        streamQuality = findViewById(R.id.stream_quality)
        streamQualityValue = findViewById(R.id.stream_quality_value)
        bandwidthLimit = findViewById(R.id.bandwidth_limit)
        menuToggle.visibility = View.GONE
        statsView.visibility = View.GONE

        hostAdapter = ArrayAdapter(this, android.R.layout.simple_list_item_1, hosts)
        hostListView.adapter = hostAdapter
        hostListView.setOnItemClickListener { _, _, position, _ ->
            connect(hosts[position])
        }

        manualAddButton.setOnClickListener { showManualHostDialog() }
        disconnectButton.setOnClickListener { disconnect() }
        statsToggle.setOnClickListener { toggleStats() }

        menuToggle.setOnClickListener {
            val shouldOpen = menuPanel.visibility != View.VISIBLE
            menuPanel.visibility = if (shouldOpen) View.VISIBLE else View.GONE
            if (shouldOpen) {
                menuPanel.post { updateMenuPosition() }
            }
        }
        touchSlop = ViewConfiguration.get(this).scaledTouchSlop
        menuToggle.setOnTouchListener(::onMenuToggleTouch)

        menuOpacity.setOnSeekBarChangeListener(object : SeekBar.OnSeekBarChangeListener {
            override fun onProgressChanged(seekBar: SeekBar?, progress: Int, fromUser: Boolean) {
                menuPanel.alpha = progress / 100f
                menuOpacityValue.text = "$progress%"
            }

            override fun onStartTrackingTouch(seekBar: SeekBar?) = Unit
            override fun onStopTrackingTouch(seekBar: SeekBar?) = Unit
        })

        val streamPreferences = getSharedPreferences("stream-settings", Context.MODE_PRIVATE)
        streamQualitySetting = streamPreferences.getInt("quality", 65).coerceIn(0, 100)
        bandwidthLimitMbps = streamPreferences.getInt("bandwidth_mbps", 0)
            .takeIf { it == 0 || it == 5 || it == 15 } ?: 0
        streamQuality.progress = streamQualitySetting
        streamQualityValue.text = "$streamQualitySetting%"
        bandwidthLimit.setSelection(
            when (bandwidthLimitMbps) {
                5 -> 0
                15 -> 1
                else -> 2
            }
        )
        streamQuality.setOnSeekBarChangeListener(object : SeekBar.OnSeekBarChangeListener {
            override fun onProgressChanged(seekBar: SeekBar?, progress: Int, fromUser: Boolean) {
                streamQualitySetting = progress
                streamQualityValue.text = "$progress%"
                streamPreferences.edit().putInt("quality", progress).apply()
                scheduleStreamSettingsUpdate()
            }

            override fun onStartTrackingTouch(seekBar: SeekBar?) = Unit
            override fun onStopTrackingTouch(seekBar: SeekBar?) = Unit
        })
        bandwidthLimit.onItemSelectedListener = object : AdapterView.OnItemSelectedListener {
            override fun onItemSelected(
                parent: AdapterView<*>?,
                view: View?,
                position: Int,
                id: Long
            ) {
                bandwidthLimitMbps = when (position) {
                    0 -> 5
                    1 -> 15
                    else -> 0
                }
                streamPreferences.edit().putInt("bandwidth_mbps", bandwidthLimitMbps).apply()
                scheduleStreamSettingsUpdate()
            }

            override fun onNothingSelected(parent: AdapterView<*>?) = Unit
        }

        readDisplayInfo()
        discoveryReceiver = HostDiscoveryReceiver(this, ::onHostFound, ::showError)
        discoveryReceiver?.start()
        mainHandler.postDelayed(refreshRunnable, HOST_REFRESH_INTERVAL_MS)
        menuToggle.post { updateMenuPosition() }
    }

    private fun readDisplayInfo() {
        val displayManager = getSystemService(Context.DISPLAY_SERVICE) as DisplayManager
        val display = displayManager.getDisplay(Display.DEFAULT_DISPLAY)
            ?: throw IllegalStateException("Không đọc được màn hình")
        val mode = display.mode
        displayWidth = maxOf(mode.physicalWidth, mode.physicalHeight)
        displayHeight = minOf(mode.physicalWidth, mode.physicalHeight)
        refreshRate = mode.refreshRate.roundToInt()

        densityDpi = resources.displayMetrics.densityDpi
        if (refreshRate <= 0) {
            refreshRate = 60
        }

        displayInfoView.text =
            "Màn hình: ${displayWidth}x${displayHeight} @ ${refreshRate}Hz | ${densityDpi} dpi"
    }

    private fun connect(host: HostInfo) {
        if (displayWidth <= 0 || displayHeight <= 0) {
            showError(IllegalArgumentException("Không đọc được độ phân giải màn hình"))
            return
        }

        try {
            Thread {
                try {
                    ConnectionRequester.request(
                        host,
                        displayWidth,
                        displayHeight,
                        refreshRate,
                        streamQualitySetting,
                        bandwidthLimitMbps
                    )
                    val logFile = java.io.File(
                        getExternalFilesDir(null) ?: filesDir,
                        "logs/stream-performance.log"
                    )
                    val receiver = StreamReceiver(this, logFile)
                    streamReceiver = receiver
                    connectedHost = host
                    runOnUiThread {
                        showStreamView()
                        startSessionStats()
                    }

                    receiver.receive(
                        host,
                        videoSurfaceProvider = { videoSurface?.takeIf { it.isValid } },
                        onFrame = { bitmap -> queueFrame(host, bitmap) },
                        onVideoFrameRendered = {
                            framesReceived.incrementAndGet()
                            runOnUiThread {
                                if (connectedHost == host && h264VideoActive) {
                                    streamView.visibility = View.GONE
                                }
                            }
                        },
                        onVideoModeChanged = { enabled ->
                            runOnUiThread {
                                h264VideoActive = enabled
                                if (!enabled) {
                                    streamView.visibility = View.VISIBLE
                                }
                            }
                        },
                        onBytesReceived = { frameSize ->
                            bytesReceived.addAndGet(frameSize.toLong())
                        },
                        onError = { ex ->
                            if (connectedHost == host) {
                                handleConnectionFailure(ex)
                            }
                        }
                    )
                } catch (ex: Exception) {
                    if (connectedHost == host) {
                        handleConnectionFailure(ex)
                    } else if (streamReceiver == null) {
                        showError(ex)
                    }
                }
            }.start()
        } catch (ex: Exception) {
            showError(ex)
        }
    }

    private fun handleConnectionFailure(ex: Exception) {
        runOnUiThread {
            val host = connectedHost
            connectedHost = null
            streamReceiver?.stop()
            streamReceiver = null
            clearFrameQueue()
            showHostMenu()
            showError(ex)
            host?.let(::notifyHostDisconnected)
        }
    }

    private fun onHostFound(host: HostInfo) {
        runOnUiThread {
            hostLastSeen[host.address] = SystemClock.elapsedRealtime()
            val existing = hosts.indexOfFirst { it.address == host.address }
            if (existing >= 0) {
                hosts[existing] = host
            } else {
                hosts.add(host)
            }
            hostAdapter.notifyDataSetChanged()
            statusView.text = "Chạm host để tạo màn hình"
        }
    }

    private fun refreshHosts() {
        val now = SystemClock.elapsedRealtime()
        val staleHosts = hosts.filter {
            !manualHosts.contains(it.address) &&
                now - (hostLastSeen[it.address] ?: 0L) > HOST_REFRESH_INTERVAL_MS
        }
        if (staleHosts.isNotEmpty()) {
            hosts.removeAll(staleHosts.toSet())
            hostLastSeen.keys.removeAll(staleHosts.map { it.address }.toSet())
            hostAdapter.notifyDataSetChanged()
            statusView.text = "Danh sách host đã làm mới"
        }
    }

    private fun showManualHostDialog() {
        val input = EditText(this).apply {
            hint = "192.168.1.10"
            setPadding(dp(16), dp(12), dp(16), dp(12))
        }

        AlertDialog.Builder(this)
            .setTitle("Thêm host thủ công")
            .setView(input)
            .setPositiveButton("Thêm") { _, _ ->
                val address = input.text.toString().trim()
                if (!isValidIpv4(address)) {
                    showError(IllegalArgumentException("IP không hợp lệ"))
                    return@setPositiveButton
                }

                manualHosts.add(address)
                val host = HostInfo("Host thủ công", address, 5002)
                val existing = hosts.indexOfFirst { it.address == address }
                if (existing >= 0) {
                    hosts[existing] = host
                } else {
                    hosts.add(host)
                }
                hostAdapter.notifyDataSetChanged()
                statusView.text = "Đã thêm host thủ công"
            }
            .setNegativeButton("Hủy", null)
            .show()
    }

    private fun isValidIpv4(address: String): Boolean {
        val parts = address.split('.')
        if (parts.size != 4) {
            return false
        }
        return parts.all { part ->
            part.isNotEmpty() &&
                part.length <= 3 &&
                part.all(Char::isDigit) &&
                (part.toIntOrNull() ?: -1) in 0..255
        }
    }

    private fun showStreamView() {
        requestedOrientation = ActivityInfo.SCREEN_ORIENTATION_LANDSCAPE
        h264VideoActive = false
        streamView.visibility = View.VISIBLE
        hostUi.visibility = View.GONE
        connectedUi.visibility = View.VISIBLE
        menuToggle.visibility = View.VISIBLE
        menuPanel.visibility = View.GONE
        statsView.visibility = if (statsVisible) View.VISIBLE else View.GONE
        menuPanel.post { updateMenuPosition() }
        enterImmersiveMode()
    }

    private fun showHostMenu() {
        requestedOrientation = ActivityInfo.SCREEN_ORIENTATION_PORTRAIT
        h264VideoActive = false
        streamView.visibility = View.GONE
        hostUi.visibility = View.VISIBLE
        connectedUi.visibility = View.GONE
        menuToggle.visibility = View.GONE
        menuPanel.visibility = View.GONE
        statsView.visibility = View.GONE
        menuPanel.post { updateMenuPosition() }
        exitImmersiveMode()
    }

    private fun showError(ex: Exception) {
        runOnUiThread {
            Toast.makeText(this, ex.message ?: ex.javaClass.simpleName, Toast.LENGTH_LONG).show()
        }
    }

    private fun disconnect() {
        val host = connectedHost
        connectedHost = null
        streamReceiver?.stop()
        streamReceiver = null
        clearFrameQueue()
        stopSessionStats()
        showHostMenu()
        statusView.text = "Đã ngắt kết nối"
        if (host != null) {
            notifyHostDisconnected(host)
        }
    }

    private fun notifyHostDisconnected(host: HostInfo) {
        Thread {
            try {
                ConnectionRequester.disconnect(host)
            } catch (ex: Exception) {
                showError(ex)
            }
        }.start()
    }

    private fun scheduleStreamSettingsUpdate() {
        mainHandler.removeCallbacks(streamSettingsRunnable)
        mainHandler.postDelayed(streamSettingsRunnable, STREAM_SETTINGS_DEBOUNCE_MS)
    }

    private fun toggleStats() {
        statsVisible = !statsVisible
        statsView.visibility = if (statsVisible) View.VISIBLE else View.GONE
        statsToggle.text = if (statsVisible) "Tắt thông số" else "Bật thông số"
        menuPanel.post { updateMenuPosition() }
    }

    private fun startSessionStats() {
        val now = SystemClock.elapsedRealtime()
        sessionStartedAt = now
        lastStatsUpdate = now
        framesReceived.set(0)
        bytesReceived.set(0L)
        lastFramesReceived = 0
        lastBytesReceived = 0L
        mainHandler.removeCallbacks(statsRunnable)
        updateSessionStatsText(0f, 0f, 0L)
        mainHandler.postDelayed(statsRunnable, STATS_INTERVAL_MS)
    }

    private fun stopSessionStats() {
        mainHandler.removeCallbacks(statsRunnable)
        updateSessionStatsText(0f, 0f, 0L)
    }

    private fun updateSessionStats() {
        val now = SystemClock.elapsedRealtime()
        val intervalMs = now - lastStatsUpdate
        val currentFrames = framesReceived.get()
        val currentBytes = bytesReceived.get()
        val fps = if (intervalMs > 0) {
            (currentFrames - lastFramesReceived) * 1_000f / intervalMs
        } else {
            0f
        }
        val bytesPerSecond = if (intervalMs > 0) {
            (currentBytes - lastBytesReceived) * 1_000f / intervalMs
        } else {
            0f
        }
        val sessionSeconds = (now - sessionStartedAt) / 1_000L

        updateSessionStatsText(fps, bytesPerSecond, sessionSeconds)
        lastStatsUpdate = now
        lastFramesReceived = currentFrames
        lastBytesReceived = currentBytes
    }

    private fun updateSessionStatsText(
        fps: Float,
        bytesPerSecond: Float,
        sessionSeconds: Long
    ) {
        val speedKbps = bytesPerSecond * 8f / 1_000f
        val speedText = if (speedKbps >= 1_000f) {
            String.format(Locale.US, "%.2f Mbps", speedKbps / 1_000f)
        } else {
            String.format(Locale.US, "%.0f Kbps", speedKbps)
        }
        val fpsText = String.format(Locale.US, "%.1f", fps)
        statsView.text =
            "FPS: $fpsText\nTốc độ mạng: $speedText\nPhiên: ${formatDuration(sessionSeconds)}"
    }

    private fun formatDuration(seconds: Long): String {
        val minutes = seconds / 60L
        val remainingSeconds = seconds % 60L
        return String.format(Locale.US, "%02d:%02d", minutes, remainingSeconds)
    }

    private fun queueFrame(host: HostInfo, bitmap: Bitmap) {
        if (connectedHost != host) {
            bitmap.recycle()
            return
        }

        val oldPending = synchronized(frameLock) {
            val previous = pendingBitmap
            pendingBitmap = bitmap
            pendingHost = host
            if (!frameScheduled) {
                frameScheduled = true
                mainHandler.post(drawLatestFrameRunnable)
            }
            previous
        }
        oldPending?.recycle()
    }

    private fun drawLatestFrame() {
        val frame = synchronized(frameLock) {
            frameScheduled = false
            val bitmap = pendingBitmap
            pendingBitmap = null
            val host = pendingHost
            pendingHost = null
            Pair(bitmap, host)
        }

        val bitmap = frame.first
        val host = frame.second
        if (bitmap == null || host == null) {
            return
        }
        if (connectedHost != host) {
            bitmap.recycle()
            return
        }

        framesReceived.incrementAndGet()
        val previous = displayedBitmap
        streamView.setImageBitmap(bitmap)
        displayedBitmap = bitmap
        previous?.recycle()
    }

    private fun clearFrameQueue() {
        mainHandler.removeCallbacks(drawLatestFrameRunnable)
        synchronized(frameLock) {
            pendingBitmap?.recycle()
            pendingBitmap = null
            pendingHost = null
            frameScheduled = false
        }
        displayedBitmap?.recycle()
        displayedBitmap = null
        streamView.setImageDrawable(null)
    }

    private fun enterImmersiveMode() {
        window.addFlags(
            WindowManager.LayoutParams.FLAG_FULLSCREEN or
                WindowManager.LayoutParams.FLAG_LAYOUT_NO_LIMITS
        )
        window.statusBarColor = Color.TRANSPARENT
        window.navigationBarColor = Color.TRANSPARENT
        if (Build.VERSION.SDK_INT >= 28) {
            window.attributes = window.attributes.apply {
                layoutInDisplayCutoutMode =
                    WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_SHORT_EDGES
            }
        }
        if (Build.VERSION.SDK_INT >= 30) {
            window.setDecorFitsSystemWindows(false)
            window.insetsController?.apply {
                hide(WindowInsets.Type.statusBars() or WindowInsets.Type.navigationBars())
                systemBarsBehavior =
                    WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
            }
        }
        window.decorView.systemUiVisibility =
            View.SYSTEM_UI_FLAG_LAYOUT_STABLE or
                View.SYSTEM_UI_FLAG_LAYOUT_HIDE_NAVIGATION or
                View.SYSTEM_UI_FLAG_LAYOUT_FULLSCREEN or
                View.SYSTEM_UI_FLAG_HIDE_NAVIGATION or
                View.SYSTEM_UI_FLAG_FULLSCREEN or
                View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY
    }

    private fun exitImmersiveMode() {
        window.clearFlags(
            WindowManager.LayoutParams.FLAG_FULLSCREEN or
                WindowManager.LayoutParams.FLAG_LAYOUT_NO_LIMITS
        )
        if (Build.VERSION.SDK_INT >= 30) {
            window.setDecorFitsSystemWindows(true)
            window.insetsController?.show(
                WindowInsets.Type.statusBars() or WindowInsets.Type.navigationBars()
            )
        }
        if (Build.VERSION.SDK_INT >= 28) {
            window.attributes = window.attributes.apply {
                layoutInDisplayCutoutMode =
                    WindowManager.LayoutParams.LAYOUT_IN_DISPLAY_CUTOUT_MODE_DEFAULT
            }
        }
        window.decorView.systemUiVisibility = 0
    }

    private fun onMenuToggleTouch(view: View, event: MotionEvent): Boolean {
        val params = view.layoutParams as? FrameLayout.LayoutParams ?: return false
        when (event.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                dragStartRawX = event.rawX
                dragStartRawY = event.rawY
                dragStartLeft = params.leftMargin
                dragStartTop = params.topMargin
                draggedMenuIcon = false
                (view.parent as? ViewParent)?.requestDisallowInterceptTouchEvent(true)
                return true
            }

            MotionEvent.ACTION_MOVE -> {
                val deltaX = event.rawX - dragStartRawX
                val deltaY = event.rawY - dragStartRawY
                if (abs(deltaX) > touchSlop || abs(deltaY) > touchSlop) {
                    draggedMenuIcon = true
                }
                if (draggedMenuIcon) {
                    moveMenuToggle(params, deltaX, deltaY)
                }
                return true
            }

            MotionEvent.ACTION_UP -> {
                if (!draggedMenuIcon) {
                    view.performClick()
                }
                return true
            }

            MotionEvent.ACTION_CANCEL -> {
                draggedMenuIcon = false
                return true
            }
        }
        return false
    }

    private fun moveMenuToggle(params: FrameLayout.LayoutParams, deltaX: Float, deltaY: Float) {
        val parent = menuToggle.parent as? View ?: return
        val maxLeft = (parent.width - menuToggle.width).coerceAtLeast(0)
        val maxTop = (parent.height - menuToggle.height).coerceAtLeast(0)
        params.leftMargin = (dragStartLeft + deltaX.roundToInt()).coerceIn(0, maxLeft)
        params.topMargin = (dragStartTop + deltaY.roundToInt()).coerceIn(0, maxTop)
        menuToggle.layoutParams = params
        updateMenuPosition()
    }

    private fun updateMenuPosition() {
        val iconParams = menuToggle.layoutParams as? FrameLayout.LayoutParams ?: return
        val panelParams = menuPanel.layoutParams as? FrameLayout.LayoutParams ?: return
        val parent = menuToggle.parent as? View ?: return
        val panelWidth = if (menuPanel.width > 0) menuPanel.width else dp(220)
        val panelHeight = if (menuPanel.height > 0) menuPanel.height else dp(120)
        val gap = dp(8)
        val rightSide = iconParams.leftMargin + menuToggle.width + gap
        val leftSide = iconParams.leftMargin - panelWidth - gap
        val desiredLeft = if (rightSide + panelWidth <= parent.width) rightSide else leftSide
        val maxLeft = (parent.width - panelWidth).coerceAtLeast(0)
        val maxTop = (parent.height - panelHeight).coerceAtLeast(0)

        panelParams.leftMargin = desiredLeft.coerceIn(0, maxLeft)
        panelParams.topMargin = iconParams.topMargin.coerceIn(0, maxTop)
        panelParams.gravity = Gravity.TOP or Gravity.START
        menuPanel.layoutParams = panelParams
    }

    private fun dp(value: Int): Int =
        (value * resources.displayMetrics.density).roundToInt()

    override fun onConfigurationChanged(newConfig: Configuration) {
        super.onConfigurationChanged(newConfig)
        menuToggle.post {
            val params = menuToggle.layoutParams as? FrameLayout.LayoutParams
            if (params != null) {
                val parent = menuToggle.parent as? View
                if (parent != null) {
                    params.leftMargin = params.leftMargin.coerceIn(
                        0,
                        (parent.width - menuToggle.width).coerceAtLeast(0)
                    )
                    params.topMargin = params.topMargin.coerceIn(
                        0,
                        (parent.height - menuToggle.height).coerceAtLeast(0)
                    )
                    menuToggle.layoutParams = params
                }
            }
            updateMenuPosition()
            if (isStreamVisible()) {
                enterImmersiveMode()
            }
        }
    }

    override fun onResume() {
        super.onResume()
        if (isStreamVisible()) {
            enterImmersiveMode()
        }
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus && isStreamVisible()) {
            enterImmersiveMode()
        }
    }

    override fun onDestroy() {
        mainHandler.removeCallbacks(refreshRunnable)
        mainHandler.removeCallbacks(statsRunnable)
        mainHandler.removeCallbacks(streamSettingsRunnable)
        clearFrameQueue()
        streamReceiver?.stop()
        videoSurface?.release()
        videoSurface = null
        connectedHost?.let(::notifyHostDisconnected)
        connectedHost = null
        discoveryReceiver?.stop()
        super.onDestroy()
    }

    private fun isStreamVisible(): Boolean {
        return streamView.visibility == View.VISIBLE || h264VideoActive
    }

    companion object {
        private const val HOST_REFRESH_INTERVAL_MS = 2_000L
        private const val STATS_INTERVAL_MS = 1_000L
        private const val STREAM_SETTINGS_DEBOUNCE_MS = 150L
    }
}
