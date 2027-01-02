package com.deskhub.mobile_hub

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.ActivityNotFoundException
import android.content.ClipData
import android.content.ContentUris
import android.content.ContentValues
import android.content.Context
import android.content.Intent
import android.content.pm.ActivityInfo
import android.content.pm.PackageManager
import android.graphics.Color
import android.media.MediaScannerConnection
import android.net.Uri
import android.net.wifi.WifiManager
import android.os.Build
import android.os.Bundle
import android.os.Environment
import android.os.Handler
import android.os.HandlerThread
import android.os.PowerManager
import android.os.Process
import android.os.VibrationAttributes
import android.os.VibrationEffect
import android.os.Vibrator
import android.os.VibratorManager
import android.provider.MediaStore
import android.provider.OpenableColumns
import android.provider.Settings
import android.speech.RecognizerIntent
import android.text.Editable
import android.text.InputType
import android.text.Selection
import android.view.KeyEvent
import android.view.MotionEvent
import android.view.View
import android.view.ViewGroup
import android.view.WindowManager
import android.view.inputmethod.BaseInputConnection
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.ExtractedText
import android.view.inputmethod.ExtractedTextRequest
import android.view.inputmethod.InputConnection
import android.view.inputmethod.InputMethodManager
import android.view.inputmethod.SurroundingText
import kotlin.math.abs
import kotlin.math.max
import kotlin.math.min
import android.webkit.MimeTypeMap
import android.webkit.WebView
import androidx.core.content.FileProvider
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsAnimationCompat
import androidx.core.view.WindowInsetsCompat
import io.flutter.embedding.android.FlutterActivity
import io.flutter.embedding.engine.FlutterEngine
import io.flutter.plugin.common.BasicMessageChannel
import io.flutter.plugin.common.BinaryCodec
import io.flutter.plugin.common.MethodChannel
import java.io.File
import java.io.FileOutputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder

class MainActivity : FlutterActivity() {
    companion object {
        private const val CHANNEL = "com.deskhub.mobile_hub/native"
        private const val DECODER_CHANNEL = "com.deskhub.mobile_hub/desktop_decoder"
        private const val MEDIA_BIN_CHANNEL = "com.deskhub.mobile_hub/desktop_media_bin"
        private const val SNAPSHOT_CHANNEL = "com.deskhub.mobile_hub/visual_snapshot"
        private const val ALERT_CHANNEL_ID = "mobilehub_ai_alerts"
        private const val REQ_VOICE_RECOGNIZE = 7910
    }

    private var methodChannel: MethodChannel? = null
    private var decoderChannel: MethodChannel? = null
    private var mediaBinChannel: BasicMessageChannel<ByteBuffer>? = null
    private var snapshotChannel: MethodChannel? = null
    private var visualSnapshotRenderer: VisualSnapshotRenderer? = null
    private var desktopDecoder: RemoteDesktopDecoder? = null
    private var desktopAudioPlayer: RemoteDesktopAudioPlayer? = null
    private var pendingVoiceResult: MethodChannel.Result? = null
    private var pendingShare: Map<String, Any?>? = null
    private var nextAlertId = 50000
    private val downloadSaveLock = Any()
    private val activePendingNames = HashSet<String>()
    private var transferWakeLock: PowerManager.WakeLock? = null
    private var transferWifiLock: WifiManager.WifiLock? = null
    private var remoteDesktopWifiLock: WifiManager.WifiLock? = null
    private var remoteDesktopLocksActive: Boolean = false
    private var hapticThread: HandlerThread? = null
    private var hapticHandler: Handler? = null
    private var cachedVibrator: Vibrator? = null
    private var cachedHasVibrator: Boolean? = null
    private var cachedHasAmplitudeControl: Boolean? = null
    private val cachedPrimitiveSupport = HashMap<Int, Boolean>()
    private val cachedTouchAttrs: VibrationAttributes? by lazy {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            VibrationAttributes.Builder()
                .setUsage(VibrationAttributes.USAGE_TOUCH)
                .build()
        } else {
            null
        }
    }
    private var lastImeVisible: Boolean? = null
    private var lastImeBottomPx: Int = -1
    private var lastImeAnimating: Boolean = false
    private var imeAnimating: Boolean = false
    private var remoteImeView: RemoteImeBridgeView? = null

    private fun emitImeMetrics(visible: Boolean, bottomPx: Int, animating: Boolean) {
        val clamped = if (bottomPx < 0) 0 else bottomPx
        if (lastImeVisible == visible && lastImeBottomPx == clamped && lastImeAnimating == animating) {
            return
        }
        lastImeVisible = visible
        lastImeBottomPx = clamped
        lastImeAnimating = animating
        methodChannel?.invokeMethod(
            "onImeVisibilityChanged",
            mapOf(
                "visible" to visible,
                "bottomPx" to clamped,
                "animating" to animating
            )
        )
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        try {
            WebView.enableSlowWholeDocumentDraw()
        } catch (_: Throwable) {}
        super.onCreate(savedInstanceState)
        val isTablet = resources.configuration.smallestScreenWidthDp >= 600
        requestedOrientation = if (isTablet) {
            ActivityInfo.SCREEN_ORIENTATION_UNSPECIFIED
        } else {
            ActivityInfo.SCREEN_ORIENTATION_PORTRAIT
        }
        WindowCompat.setDecorFitsSystemWindows(window, false)
        @Suppress("DEPRECATION")
        window.statusBarColor = Color.TRANSPARENT
        @Suppress("DEPRECATION")
        window.navigationBarColor = Color.TRANSPARENT
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            window.isStatusBarContrastEnforced = false
            window.isNavigationBarContrastEnforced = false
        }
        ViewCompat.setOnApplyWindowInsetsListener(window.decorView) { view, insets ->
            if (!imeAnimating) {
                val imeVisible = insets.isVisible(WindowInsetsCompat.Type.ime())
                val imeBottom = if (imeVisible) {
                    insets.getInsets(WindowInsetsCompat.Type.ime()).bottom
                } else {
                    0
                }
                emitImeMetrics(imeVisible, imeBottom, animating = false)
            }
            ViewCompat.onApplyWindowInsets(view, insets)
        }
        ViewCompat.setWindowInsetsAnimationCallback(
            window.decorView,
            object : WindowInsetsAnimationCompat.Callback(DISPATCH_MODE_CONTINUE_ON_SUBTREE) {
                override fun onPrepare(animation: WindowInsetsAnimationCompat) {
                    if ((animation.typeMask and WindowInsetsCompat.Type.ime()) != 0) {
                        imeAnimating = true
                    }
                }

                override fun onProgress(
                    insets: WindowInsetsCompat,
                    runningAnimations: MutableList<WindowInsetsAnimationCompat>
                ): WindowInsetsCompat {
                    val hasImeAnim = runningAnimations.any {
                        (it.typeMask and WindowInsetsCompat.Type.ime()) != 0
                    }
                    if (hasImeAnim) {
                        val imeBottom = insets.getInsets(WindowInsetsCompat.Type.ime()).bottom
                        emitImeMetrics(visible = imeBottom > 0, bottomPx = imeBottom, animating = true)
                    }
                    return insets
                }

                override fun onEnd(animation: WindowInsetsAnimationCompat) {
                    if ((animation.typeMask and WindowInsetsCompat.Type.ime()) != 0) {
                        imeAnimating = false
                        val root = ViewCompat.getRootWindowInsets(window.decorView)
                        val imeVisible = root?.isVisible(WindowInsetsCompat.Type.ime()) == true
                        val imeBottom = if (imeVisible) {
                            root?.getInsets(WindowInsetsCompat.Type.ime())?.bottom ?: 0
                        } else {
                            0
                        }
                        emitImeMetrics(imeVisible, imeBottom, animating = false)
                    }
                }
            }
        )
    }

    override fun configureFlutterEngine(flutterEngine: FlutterEngine) {
        super.configureFlutterEngine(flutterEngine)
        flutterEngine.platformViewsController.registry.registerViewFactory(
            "com.deskhub.mobile_hub/visual_webview",
            VisualWebViewFactory(flutterEngine.dartExecutor.binaryMessenger)
        )
        val snapRenderer = VisualSnapshotRenderer(this)
        visualSnapshotRenderer = snapRenderer
        val sChannel = MethodChannel(flutterEngine.dartExecutor.binaryMessenger, SNAPSHOT_CHANNEL)
        snapshotChannel = sChannel
        sChannel.setMethodCallHandler { call, result ->
            when (call.method) {
                "renderSnapshot" -> {
                    val html = call.argument<String>("html") ?: ""
                    val themeCss = call.argument<String>("themeCss") ?: ""
                    val bgHex = call.argument<String>("bgHex") ?: "#FFFFFF"
                    val vw = call.argument<Int>("viewportWidth") ?: 340
                    val maxH = call.argument<Int>("maxHeight") ?: 360
                    val mode = call.argument<String>("layoutMode") ?: "auto"
                    snapRenderer.render(html, themeCss, bgHex, vw, maxH, mode, result)
                }
                else -> result.notImplemented()
            }
        }
        ensureAlertChannel()
        val channel = MethodChannel(flutterEngine.dartExecutor.binaryMessenger, CHANNEL)
        methodChannel = channel
        channel.setMethodCallHandler { call, result ->
            when (call.method) {
                "getInitialShared" -> {
                    result.success(pendingShare)
                    pendingShare = null
                }
                "startKeepAlive" -> {
                    val transferLock = call.argument<Boolean>("transferLock")
                    if (transferLock != null) {
                        setTransferLocks(transferLock)
                    }
                    result.success(true)
                }
                "stopKeepAlive" -> {
                    setTransferLocks(false)
                    stopService(Intent(this, KeepAliveService::class.java))
                    result.success(true)
                }
                "setRemoteDesktopLocks" -> {
                    val active = call.argument<Boolean>("active") ?: false
                    setRemoteDesktopLocks(active)
                    result.success(true)
                }
                "isIgnoringBatteryOptimizations" -> {
                    result.success(isBatteryOptimizationIgnored())
                }
                "requestIgnoreBatteryOptimizations" -> {
                    result.success(requestBatteryOptimizationExemption())
                }
                "showAlert" -> {
                    val title = call.argument<String>("title") ?: "DeskHub 提醒"
                    val body = call.argument<String>("body") ?: ""
                    val vibrate = call.argument<Boolean>("vibrate") ?: true
                    showAlertNotification(title, body, vibrate)
                    result.success(true)
                }
                "vibrateLight" -> {
                    triggerVibration(35)
                    result.success(true)
                }
                "vibrateHaptic" -> {
                    val kind = call.argument<String>("kind") ?: "tap"
                    triggerHaptic(kind)
                    result.success(true)
                }
                "getDownloadsDir" -> {
                    @Suppress("DEPRECATION")
                    val pub = File(
                        Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS),
                        "MobileHub"
                    )
                    result.success(pub.absolutePath)
                }
                "getAppVersion" -> {
                    try {
                        val info = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                            packageManager.getPackageInfo(
                                packageName,
                                PackageManager.PackageInfoFlags.of(0)
                            )
                        } else {
                            @Suppress("DEPRECATION")
                            packageManager.getPackageInfo(packageName, 0)
                        }
                        val code = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.P) {
                            info.longVersionCode
                        } else {
                            @Suppress("DEPRECATION")
                            info.versionCode.toLong()
                        }
                        result.success(
                            mapOf(
                                "versionName" to (info.versionName ?: ""),
                                "versionCode" to code
                            )
                        )
                    } catch (_: Throwable) {
                        result.success(null)
                    }
                }
                "saveToPublicDownloads" -> {
                    val tempPath = call.argument<String>("tempPath") ?: ""
                    val fileName = call.argument<String>("fileName") ?: ""
                    val mime = call.argument<String>("mime") ?: ""
                    Thread {
                        val res = saveToPublicDownloads(tempPath, fileName, mime)
                        runOnUiThread { result.success(res) }
                    }.start()
                }
                "openFile" -> {
                    val path = call.argument<String>("path") ?: ""
                    val mime = call.argument<String>("mime") ?: ""
                    result.success(openLocalFile(path, mime))
                }
                "shareFile" -> {
                    val path = call.argument<String>("path") ?: ""
                    val mime = call.argument<String>("mime") ?: ""
                    result.success(shareLocalFile(path, mime))
                }
                "openUrl" -> {
                    val url = call.argument<String>("url") ?: ""
                    result.success(openExternalUrl(url))
                }
                "deleteFile" -> {
                    val path = call.argument<String>("path") ?: ""
                    Thread {
                        val res = deleteLocalFile(path)
                        runOnUiThread { result.success(res) }
                    }.start()
                }
                "showInputMethodPicker" -> {
                    try {
                        val imm = getSystemService(Context.INPUT_METHOD_SERVICE) as InputMethodManager
                        imm.showInputMethodPicker()
                        result.success(true)
                    } catch (_: Exception) {
                        result.success(false)
                    }
                }
                "showSoftKeyboard" -> {
                    try {
                        val imm = getSystemService(Context.INPUT_METHOD_SERVICE) as InputMethodManager
                        val target = currentFocus ?: window.decorView
                        target.post {
                            imm.showSoftInput(currentFocus ?: target, InputMethodManager.SHOW_IMPLICIT)
                        }
                        target.postDelayed({
                            imm.showSoftInput(currentFocus ?: target, InputMethodManager.SHOW_IMPLICIT)
                        }, 80)
                        result.success(true)
                    } catch (_: Exception) {
                        result.success(false)
                    }
                }
                "openRemoteIme" -> {
                    runOnUiThread {
                        result.success(openNativeRemoteIme())
                    }
                }
                "closeRemoteIme" -> {
                    runOnUiThread {
                        closeNativeRemoteIme()
                        result.success(true)
                    }
                }
                "isImeVisible" -> {
                    val visible = ViewCompat.getRootWindowInsets(window.decorView)
                        ?.isVisible(WindowInsetsCompat.Type.ime())
                        ?: (lastImeVisible == true)
                    result.success(visible)
                }
                "launchVoiceRecognition" -> {
                    val prompt = call.argument<String>("prompt") ?: "请说话，识别结果将自动输入到电脑"
                    launchSystemVoiceRecognition(prompt, result)
                }
                else -> result.notImplemented()
            }
        }

        val messenger = flutterEngine.dartExecutor.binaryMessenger
        val dChannel = MethodChannel(messenger, DECODER_CHANNEL)
        decoderChannel = dChannel
        val dec = RemoteDesktopDecoder(flutterEngine.renderer) { event, args ->
            dChannel.invokeMethod(event, args)
        }
        desktopDecoder = dec
        val audioPlayer = RemoteDesktopAudioPlayer()
        desktopAudioPlayer = audioPlayer

        // Background-TaskQueue binary media channel: delivers H.264/HEVC video & IMA-ADPCM audio
        // frames directly from Dart to background worker threads with zero Main-Thread hops and
        // zero StandardMethodCodec Map/String boxing overhead.
        val mediaTaskQueue = messenger.makeBackgroundTaskQueue()
        val binChannel = BasicMessageChannel(
            messenger,
            MEDIA_BIN_CHANNEL,
            BinaryCodec.INSTANCE,
            mediaTaskQueue
        )
        mediaBinChannel = binChannel
        binChannel.setMessageHandler { msg, reply ->
            try {
                if (msg != null && msg.remaining() > 14) {
                    val dup = msg.slice().order(ByteOrder.BIG_ENDIAN)
                    val kind = dup.get().toInt() and 0xFF
                    val flags = dup.get().toInt() and 0xFF
                    if (kind == 1) {
                        val w = dup.short.toInt() and 0xFFFF
                        val h = dup.short.toInt() and 0xFFFF
                        val ptsUs = dup.long
                        val payloadLen = dup.remaining()
                        if (payloadLen > 0) {
                            val bytes = ByteArray(payloadLen)
                            dup.get(bytes)
                            val codecType = if ((flags and 1) != 0) {
                                RemoteDesktopDecoder.CODEC_HEVC
                            } else {
                                RemoteDesktopDecoder.CODEC_H264
                            }
                            val isKey = (flags and 2) != 0
                            dec.feed(bytes, w, h, ptsUs, isKey, codecType)
                        }
                    } else if (kind == 2) {
                        val sampleRate = dup.int
                        val channels = dup.short.toInt() and 0xFFFF
                        dup.position(14)
                        val payloadLen = dup.remaining()
                        if (payloadLen > 0) {
                            val bytes = ByteArray(payloadLen)
                            dup.get(bytes)
                            audioPlayer.feed(bytes, sampleRate, channels)
                        }
                    }
                }
            } catch (_: Throwable) {
            } finally {
                reply.reply(null)
            }
        }
        dChannel.setMethodCallHandler { call, result ->
            when (call.method) {
                "supportsHevc" -> {
                    result.success(dec.supportsHevc())
                }
                "create" -> {
                    val w = call.argument<Int>("width") ?: 1280
                    val h = call.argument<Int>("height") ?: 720
                    result.success(dec.create(w, h))
                }
                "feedVideo", "feedH264" -> {
                    val data = call.argument<ByteArray>("data")
                    val w = call.argument<Int>("width") ?: 1280
                    val h = call.argument<Int>("height") ?: 720
                    val ptsUs = (call.argument<Number>("ptsUs"))?.toLong() ?: 0L
                    val isKey = call.argument<Boolean>("isKeyFrame") ?: false
                    val codecStr = call.argument<String>("codec") ?: "h264"
                    val codecType = if (codecStr.equals("hevc", ignoreCase = true)) {
                        RemoteDesktopDecoder.CODEC_HEVC
                    } else {
                        RemoteDesktopDecoder.CODEC_H264
                    }
                    result.success(if (data != null) dec.feed(data, w, h, ptsUs, isKey, codecType) else false)
                }
                "feedAudio" -> {
                    val data = call.argument<ByteArray>("data")
                    val sampleRate = call.argument<Int>("sampleRate") ?: 48000
                    val channels = call.argument<Int>("channels") ?: 2
                    result.success(if (data != null) audioPlayer.feed(data, sampleRate, channels) else false)
                }
                "resetAudio" -> {
                    audioPlayer.reset()
                    result.success(true)
                }
                "reset" -> {
                    dec.reset()
                    audioPlayer.reset()
                    result.success(true)
                }
                "dispose" -> {
                    dec.dispose()
                    audioPlayer.reset()
                    result.success(true)
                }
                else -> result.notImplemented()
            }
        }
        handleIncomingIntent(intent, deliverImmediately = false)
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        handleIncomingIntent(intent, deliverImmediately = true)
    }

    private fun handleIncomingIntent(intent: Intent?, deliverImmediately: Boolean) {
        if (intent == null) return
        val action = intent.action ?: return
        pruneOldShareCache()
        val batchDir = File(File(cacheDir, "shared_inbox"), System.currentTimeMillis().toString()).apply { mkdirs() }
        val payload: Map<String, Any?>? = when (action) {
            Intent.ACTION_SEND -> {
                val text = intent.getStringExtra(Intent.EXTRA_TEXT)
                val uris = collectSharedUris(intent, multiple = false)
                if (uris.isNotEmpty()) {
                    val copied = uris.mapNotNull { copyUriToCache(it, batchDir) }
                    if (copied.isNotEmpty()) mapOf("kind" to "files", "paths" to copied) else null
                } else if (!text.isNullOrBlank()) {
                    mapOf("kind" to "text", "text" to text)
                } else null
            }
            Intent.ACTION_SEND_MULTIPLE -> {
                val uris = collectSharedUris(intent, multiple = true)
                val copied = uris.mapNotNull { copyUriToCache(it, batchDir) }
                if (copied.isNotEmpty()) mapOf("kind" to "files", "paths" to copied) else null
            }
            else -> null
        }
        if (payload == null) return
        if (deliverImmediately && methodChannel != null) {
            methodChannel?.invokeMethod("onShared", payload)
        } else {
            pendingShare = payload
        }
    }

    private fun collectSharedUris(intent: Intent, multiple: Boolean): List<Uri> {
        val result = LinkedHashSet<Uri>()
        if (multiple) {
            result.addAll(getParcelableUriList(intent, Intent.EXTRA_STREAM))
        } else {
            getParcelableUri(intent, Intent.EXTRA_STREAM)?.let { result.add(it) }
        }
        val clip = intent.clipData
        if (clip != null) {
            for (i in 0 until clip.itemCount) {
                clip.getItemAt(i)?.uri?.let { result.add(it) }
            }
        }
        return result.toList()
    }

    private fun getParcelableUri(intent: Intent, key: String): Uri? {
        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            intent.getParcelableExtra(key, Uri::class.java)
        } else {
            @Suppress("DEPRECATION")
            intent.getParcelableExtra(key)
        }
    }

    private fun getParcelableUriList(intent: Intent, key: String): List<Uri> {
        return if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
            intent.getParcelableArrayListExtra(key, Uri::class.java) ?: emptyList()
        } else {
            @Suppress("DEPRECATION")
            intent.getParcelableArrayListExtra<Uri>(key) ?: emptyList()
        }
    }

    private fun pruneOldShareCache() {
        try {
            val root = File(cacheDir, "shared_inbox")
            if (!root.exists()) return
            val cutoff = System.currentTimeMillis() - 2L * 60L * 60L * 1000L
            root.listFiles()?.forEach { child ->
                if (child.lastModified() < cutoff) child.deleteRecursively()
            }
        } catch (_: Exception) {
        }
    }

    private fun copyUriToCache(uri: Uri, outDir: File): String? {
        return try {
            val name = queryDisplayName(uri) ?: "shared_${System.currentTimeMillis()}"
            val safe = name.replace(Regex("[\\\\/:*?\"<>|]"), "_").ifBlank { "shared.bin" }
            var outFile = File(outDir, safe)
            if (outFile.exists()) {
                val dot = safe.lastIndexOf('.')
                val stem = if (dot > 0) safe.substring(0, dot) else safe
                val ext = if (dot > 0) safe.substring(dot) else ""
                var idx = 1
                while (outFile.exists()) {
                    outFile = File(outDir, "${stem}_$idx$ext")
                    idx++
                }
            }
            contentResolver.openInputStream(uri)?.use { input ->
                FileOutputStream(outFile).use { output ->
                    input.copyTo(output)
                }
            } ?: return null
            outFile.absolutePath
        } catch (_: Exception) {
            null
        }
    }

    private fun queryDisplayName(uri: Uri): String? {
        contentResolver.query(uri, arrayOf(OpenableColumns.DISPLAY_NAME), null, null, null)?.use { cursor ->
            if (cursor.moveToFirst()) {
                val idx = cursor.getColumnIndex(OpenableColumns.DISPLAY_NAME)
                if (idx >= 0) return cursor.getString(idx)
            }
        }
        return uri.lastPathSegment
    }

    private fun ensureAlertChannel() {
        stopService(Intent(this, KeepAliveService::class.java))
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val mgr = getSystemService(NotificationManager::class.java)
            try { mgr.deleteNotificationChannel("mobilehub_keepalive") } catch (_: Exception) {}
            try { mgr.deleteNotificationChannel("mobilehub_keepalive_silent") } catch (_: Exception) {}
            if (mgr.getNotificationChannel(ALERT_CHANNEL_ID) == null) {
                val ch = NotificationChannel(
                    ALERT_CHANNEL_ID,
                    "AI 会话离座提醒",
                    NotificationManager.IMPORTANCE_HIGH
                ).apply {
                    enableVibration(true)
                }
                mgr.createNotificationChannel(ch)
            }
        }
    }

    private fun setTransferLocks(active: Boolean) {
        if (active) {
            try {
                val pm = getSystemService(Context.POWER_SERVICE) as PowerManager
                if (transferWakeLock == null) {
                    transferWakeLock = pm.newWakeLock(
                        PowerManager.PARTIAL_WAKE_LOCK,
                        "MobileHub::TransferWakeLock"
                    ).apply { setReferenceCounted(false) }
                }
                if (transferWakeLock?.isHeld == false) {
                    transferWakeLock?.acquire(30 * 60 * 1000L)
                }
            } catch (_: Exception) {}
            try {
                val wm = applicationContext.getSystemService(Context.WIFI_SERVICE) as WifiManager
                if (transferWifiLock == null) {
                    val mode = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                        WifiManager.WIFI_MODE_FULL_LOW_LATENCY
                    } else {
                        @Suppress("DEPRECATION")
                        WifiManager.WIFI_MODE_FULL_HIGH_PERF
                    }
                    transferWifiLock = wm.createWifiLock(mode, "MobileHub::TransferWifiLock").apply {
                        setReferenceCounted(false)
                    }
                }
                if (transferWifiLock?.isHeld == false) {
                    transferWifiLock?.acquire()
                }
            } catch (_: Exception) {}
        } else {
            try { if (transferWakeLock?.isHeld == true) transferWakeLock?.release() } catch (_: Exception) {}
            try { if (transferWifiLock?.isHeld == true) transferWifiLock?.release() } catch (_: Exception) {}
        }
    }

    private fun setRemoteDesktopLocks(active: Boolean) {
        if (remoteDesktopLocksActive == active) return
        remoteDesktopLocksActive = active
        runOnUiThread {
            try {
                if (active) {
                    window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
                } else {
                    window.clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
                }
            } catch (_: Exception) {}
        }
        if (active) {
            try {
                val wm = applicationContext.getSystemService(Context.WIFI_SERVICE) as WifiManager
                if (remoteDesktopWifiLock == null) {
                    val mode = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                        WifiManager.WIFI_MODE_FULL_LOW_LATENCY
                    } else {
                        @Suppress("DEPRECATION")
                        WifiManager.WIFI_MODE_FULL_HIGH_PERF
                    }
                    remoteDesktopWifiLock = wm.createWifiLock(mode, "MobileHub::RemoteDesktopWifiLock").apply {
                        setReferenceCounted(false)
                    }
                }
                if (remoteDesktopWifiLock?.isHeld == false) {
                    remoteDesktopWifiLock?.acquire()
                }
            } catch (_: Exception) {}
        } else {
            try {
                if (remoteDesktopWifiLock?.isHeld == true) {
                    remoteDesktopWifiLock?.release()
                }
            } catch (_: Exception) {}
        }
    }

    override fun onDestroy() {
        mediaBinChannel?.setMessageHandler(null)
        mediaBinChannel = null
        visualSnapshotRenderer?.dispose()
        visualSnapshotRenderer = null
        snapshotChannel?.setMethodCallHandler(null)
        snapshotChannel = null
        desktopDecoder?.dispose()
        desktopDecoder = null
        desktopAudioPlayer?.dispose()
        desktopAudioPlayer = null
        pendingVoiceResult?.success(mapOf("ok" to false, "error" to "canceled"))
        pendingVoiceResult = null
        setRemoteDesktopLocks(false)
        setTransferLocks(false)
        try {
            hapticThread?.quitSafely()
        } catch (_: Exception) {}
        hapticThread = null
        hapticHandler = null
        super.onDestroy()
    }

    @Suppress("DEPRECATION")
    private fun launchSystemVoiceRecognition(prompt: String, result: MethodChannel.Result) {
        pendingVoiceResult?.success(mapOf("ok" to false, "error" to "replaced"))
        pendingVoiceResult = null
        val intent = Intent(RecognizerIntent.ACTION_RECOGNIZE_SPEECH).apply {
            putExtra(RecognizerIntent.EXTRA_LANGUAGE_MODEL, RecognizerIntent.LANGUAGE_MODEL_FREE_FORM)
            putExtra(RecognizerIntent.EXTRA_PROMPT, prompt)
            putExtra(RecognizerIntent.EXTRA_MAX_RESULTS, 1)
        }
        try {
            pendingVoiceResult = result
            startActivityForResult(intent, REQ_VOICE_RECOGNIZE)
        } catch (_: ActivityNotFoundException) {
            pendingVoiceResult = null
            result.success(mapOf("ok" to false, "error" to "未检测到系统语音识别服务，请直接点击手机输入法键盘上的麦克风图标"))
        } catch (e: Exception) {
            pendingVoiceResult = null
            result.success(mapOf("ok" to false, "error" to "拉起语音输入失败：${e.message}"))
        }
    }

    @Suppress("DEPRECATION")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        if (requestCode == REQ_VOICE_RECOGNIZE) {
            val cb = pendingVoiceResult
            pendingVoiceResult = null
            if (cb != null) {
                if (resultCode == RESULT_OK && data != null) {
                    val matches = data.getStringArrayListExtra(RecognizerIntent.EXTRA_RESULTS)
                    val text = matches?.firstOrNull()?.trim() ?: ""
                    if (text.isNotEmpty()) {
                        cb.success(mapOf("ok" to true, "text" to text))
                    } else {
                        cb.success(mapOf("ok" to false, "error" to "未识别到语音内容"))
                    }
                } else {
                    cb.success(mapOf("ok" to false, "canceled" to true))
                }
            }
            return
        }
        super.onActivityResult(requestCode, resultCode, data)
    }

    private fun showAlertNotification(title: String, body: String, vibrate: Boolean) {
        if (vibrate) triggerVibration(180)
        try {
            val mgr = getSystemService(NotificationManager::class.java)
            val launch = packageManager.getLaunchIntentForPackage(packageName)?.apply {
                addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP)
            }
            val pending = PendingIntent.getActivity(
                this,
                1,
                launch,
                PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
            )
            val builder = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                Notification.Builder(this, ALERT_CHANNEL_ID)
            } else {
                @Suppress("DEPRECATION")
                Notification.Builder(this)
            }
            val n = builder
                .setContentTitle(title)
                .setContentText(body)
                .setSmallIcon(R.drawable.ic_stat_mobilehub)
                .setAutoCancel(true)
                .setContentIntent(pending)
                .build()
            mgr.notify(nextAlertId++, n)
        } catch (_: Exception) {
        }
    }

    private fun triggerVibration(ms: Long) {
        try {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                val vm = getSystemService(Context.VIBRATOR_MANAGER_SERVICE) as VibratorManager
                vm.defaultVibrator.vibrate(VibrationEffect.createOneShot(ms, VibrationEffect.DEFAULT_AMPLITUDE))
            } else {
                @Suppress("DEPRECATION")
                val v = getSystemService(Context.VIBRATOR_SERVICE) as Vibrator
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                    v.vibrate(VibrationEffect.createOneShot(ms, VibrationEffect.DEFAULT_AMPLITUDE))
                } else {
                    @Suppress("DEPRECATION")
                    v.vibrate(ms)
                }
            }
        } catch (_: Exception) {
        }
    }

    private fun ensureHapticHandler(): Handler {
        var h = hapticHandler
        if (h == null) {
            val t = HandlerThread("MobileHubHaptics", Process.THREAD_PRIORITY_MORE_FAVORABLE)
            t.start()
            hapticThread = t
            h = Handler(t.looper)
            hapticHandler = h
        }
        return h
    }

    private fun triggerHaptic(kind: String) {
        ensureHapticHandler().post {
            triggerHapticOnWorker(kind)
        }
    }

    private fun triggerHapticOnWorker(kind: String) {
        try {
            val vibrator = cachedVibrator ?: run {
                val v = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                    val vm = getSystemService(Context.VIBRATOR_MANAGER_SERVICE) as VibratorManager
                    vm.defaultVibrator
                } else {
                    @Suppress("DEPRECATION")
                    getSystemService(Context.VIBRATOR_SERVICE) as Vibrator
                }
                cachedVibrator = v
                v
            }
            val hasVib = cachedHasVibrator ?: vibrator.hasVibrator().also { cachedHasVibrator = it }
            if (!hasVib) return

            val touchAttrs = cachedTouchAttrs

            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                val (primitive, scale) = when (kind) {
                    "wheel_tick" -> Pair(VibrationEffect.Composition.PRIMITIVE_LOW_TICK, 0.20f)
                    "tap" -> Pair(VibrationEffect.Composition.PRIMITIVE_TICK, 0.28f)
                    "drag_end" -> Pair(VibrationEffect.Composition.PRIMITIVE_LOW_TICK, 0.26f)
                    "double_tap" -> Pair(VibrationEffect.Composition.PRIMITIVE_CLICK, 0.34f)
                    "right_click" -> Pair(VibrationEffect.Composition.PRIMITIVE_CLICK, 0.36f)
                    "drag_start" -> Pair(VibrationEffect.Composition.PRIMITIVE_CLICK, 0.34f)
                    else -> Pair(VibrationEffect.Composition.PRIMITIVE_TICK, 0.28f)
                }
                val supported = cachedPrimitiveSupport.getOrPut(primitive) {
                    vibrator.areAllPrimitivesSupported(primitive)
                }
                if (supported) {
                    val effect = VibrationEffect.startComposition()
                        .addPrimitive(primitive, scale)
                        .compose()
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU && touchAttrs != null) {
                        vibrator.vibrate(effect, touchAttrs)
                    } else {
                        vibrator.vibrate(effect)
                    }
                    return
                }
            }

            // Fallback: amplitude-controlled micro one-shot (API 26+)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                val (ms, amp) = when (kind) {
                    "wheel_tick" -> Pair(4L, 24)
                    "tap" -> Pair(6L, 38)
                    "drag_end" -> Pair(5L, 30)
                    "double_tap" -> Pair(8L, 50)
                    "right_click" -> Pair(9L, 54)
                    "drag_start" -> Pair(8L, 48)
                    else -> Pair(6L, 38)
                }
                val hasAmp = cachedHasAmplitudeControl ?: vibrator.hasAmplitudeControl().also {
                    cachedHasAmplitudeControl = it
                }
                val effectiveAmp = if (hasAmp) amp else VibrationEffect.DEFAULT_AMPLITUDE
                val effect = VibrationEffect.createOneShot(ms, effectiveAmp)
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU && touchAttrs != null) {
                    vibrator.vibrate(effect, touchAttrs)
                } else {
                    vibrator.vibrate(effect)
                }
            } else {
                @Suppress("DEPRECATION")
                vibrator.vibrate(8)
            }
        } catch (_: Exception) {
        }
    }

    private fun resolveMimeType(file: File, hintMime: String): String {
        val ext = file.extension.lowercase()
        val explicit = when (ext) {
            "apk" -> "application/vnd.android.package-archive"
            "pdf" -> "application/pdf"
            "doc" -> "application/msword"
            "docx" -> "application/vnd.openxmlformats-officedocument.wordprocessingml.document"
            "xls" -> "application/vnd.ms-excel"
            "xlsx" -> "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"
            "ppt" -> "application/vnd.ms-powerpoint"
            "pptx" -> "application/vnd.openxmlformats-officedocument.presentationml.presentation"
            "csv" -> "text/csv"
            "txt", "md", "log", "json", "xml", "yaml", "yml", "sql", "ini", "conf",
            "dart", "kt", "java", "cs", "py", "js", "ts", "html", "css", "sh", "ps1" -> "text/plain"
            "jpg", "jpeg" -> "image/jpeg"
            "png" -> "image/png"
            "webp" -> "image/webp"
            "gif" -> "image/gif"
            "bmp" -> "image/bmp"
            "heic", "heif" -> "image/heic"
            "svg" -> "image/svg+xml"
            "mp4", "m4v" -> "video/mp4"
            "mov" -> "video/quicktime"
            "mkv" -> "video/x-matroska"
            "avi" -> "video/x-msvideo"
            "webm" -> "video/webm"
            "mp3" -> "audio/mpeg"
            "wav" -> "audio/wav"
            "flac" -> "audio/flac"
            "aac" -> "audio/aac"
            "m4a" -> "audio/mp4"
            "ogg", "opus" -> "audio/ogg"
            "zip" -> "application/zip"
            "rar" -> "application/vnd.rar"
            "7z" -> "application/x-7z-compressed"
            "gz" -> "application/gzip"
            else -> null
        }
        if (explicit != null) return explicit
        if (ext.isNotEmpty()) {
            val mapped = MimeTypeMap.getSingleton().getMimeTypeFromExtension(ext)
            if (!mapped.isNullOrBlank()) return mapped
        }
        if (hintMime.isNotBlank() && hintMime != "application/octet-stream") {
            return hintMime
        }
        return "*/*"
    }

    private fun findMediaStoreDownloadUri(path: String): Uri? {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) return null
        return try {
            val projection = arrayOf(MediaStore.MediaColumns._ID)
            contentResolver.query(
                MediaStore.Downloads.EXTERNAL_CONTENT_URI,
                projection,
                "${MediaStore.MediaColumns.DATA} = ?",
                arrayOf(path),
                "${MediaStore.MediaColumns.DATE_ADDED} DESC"
            )?.use { cursor ->
                if (cursor.moveToFirst()) {
                    val id = cursor.getLong(0)
                    ContentUris.withAppendedId(MediaStore.Downloads.EXTERNAL_CONTENT_URI, id)
                } else null
            }
        } catch (_: Exception) {
            null
        }
    }

    private fun isBatteryOptimizationIgnored(): Boolean {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.M) return true
        return try {
            val pm = getSystemService(Context.POWER_SERVICE) as PowerManager
            pm.isIgnoringBatteryOptimizations(packageName)
        } catch (_: Exception) {
            false
        }
    }

    private fun requestBatteryOptimizationExemption(): Boolean {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.M) return true
        return try {
            val intent = Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS).apply {
                data = Uri.parse("package:$packageName")
                addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            }
            startActivity(intent)
            true
        } catch (_: Exception) {
            try {
                val fallback = Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS).apply {
                    addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                }
                startActivity(fallback)
                true
            } catch (_: Exception) {
                false
            }
        }
    }

    private fun downloadNameExists(fileName: String): Boolean {
        if (activePendingNames.contains(fileName.lowercase())) return true
        @Suppress("DEPRECATION")
        val pubDir = File(
            Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS),
            "MobileHub"
        )
        if (File(pubDir, fileName).exists()) return true
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            try {
                val queryUri = MediaStore.setIncludePending(MediaStore.Downloads.EXTERNAL_CONTENT_URI)
                val rel = "${Environment.DIRECTORY_DOWNLOADS}/MobileHub"
                contentResolver.query(
                    queryUri,
                    arrayOf(MediaStore.MediaColumns._ID),
                    "${MediaStore.MediaColumns.DISPLAY_NAME} = ? AND (${MediaStore.MediaColumns.RELATIVE_PATH} = ? OR ${MediaStore.MediaColumns.RELATIVE_PATH} = ?)",
                    arrayOf(fileName, "$rel/", rel),
                    null
                )?.use { cursor ->
                    if (cursor.moveToFirst()) return true
                }
            } catch (_: Exception) {}
        }
        return false
    }

    private fun findUniqueDownloadName(fileName: String): String {
        if (!downloadNameExists(fileName)) return fileName
        val dot = fileName.lastIndexOf('.')
        val stem = if (dot > 0) fileName.substring(0, dot) else fileName
        val ext = if (dot > 0) fileName.substring(dot) else ""
        for (i in 1 until 10000) {
            val candidate = "$stem($i)$ext"
            if (!downloadNameExists(candidate)) return candidate
        }
        return "${stem}_${System.currentTimeMillis()}$ext"
    }

    private fun saveToPublicDownloads(tempPath: String, fileName: String, hintMime: String): Map<String, Any> {
        val src = File(tempPath)
        if (!src.exists() || !src.isFile) {
            return mapOf("ok" to false, "error" to "临时文件不存在")
        }
        val cleanName = fileName.replace(Regex("[\\\\/:*?\"<>|]"), "_").ifBlank { src.name }
        val mime = resolveMimeType(File(cleanName), hintMime)

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            var insertedUri: Uri? = null
            var reservedKey: String? = null
            try {
                val (uri, uniqueName) = synchronized(downloadSaveLock) {
                    val chosenName = findUniqueDownloadName(cleanName)
                    activePendingNames.add(chosenName.lowercase())
                    reservedKey = chosenName.lowercase()
                    val values = ContentValues().apply {
                        put(MediaStore.MediaColumns.DISPLAY_NAME, chosenName)
                        put(MediaStore.MediaColumns.MIME_TYPE, if (mime == "*/*") "application/octet-stream" else mime)
                        put(MediaStore.MediaColumns.RELATIVE_PATH, "${Environment.DIRECTORY_DOWNLOADS}/MobileHub")
                        put(MediaStore.MediaColumns.IS_PENDING, 1)
                    }
                    val created = contentResolver.insert(MediaStore.Downloads.EXTERNAL_CONTENT_URI, values)
                        ?: throw IllegalStateException("MediaStore.Downloads insert returned null")
                    Pair(created, chosenName)
                }
                insertedUri = uri
                contentResolver.openOutputStream(uri)?.use { out ->
                    src.inputStream().use { input ->
                        input.copyTo(out, 64 * 1024)
                    }
                    out.flush()
                } ?: throw IllegalStateException("Cannot open output stream for $uri")

                val doneValues = ContentValues().apply {
                    put(MediaStore.MediaColumns.IS_PENDING, 0)
                }
                contentResolver.update(uri, doneValues, null, null)

                var actualPath = ""
                var actualName = uniqueName
                try {
                    contentResolver.query(
                        uri,
                        arrayOf(MediaStore.MediaColumns.DATA, MediaStore.MediaColumns.DISPLAY_NAME),
                        null,
                        null,
                        null
                    )?.use { c ->
                        if (c.moveToFirst()) {
                            val dataIdx = c.getColumnIndex(MediaStore.MediaColumns.DATA)
                            val nameIdx = c.getColumnIndex(MediaStore.MediaColumns.DISPLAY_NAME)
                            if (dataIdx >= 0) actualPath = c.getString(dataIdx) ?: ""
                            if (nameIdx >= 0 && !c.getString(nameIdx).isNullOrBlank()) {
                                actualName = c.getString(nameIdx)
                            }
                        }
                    }
                } catch (_: Exception) {}

                if (actualPath.isBlank()) {
                    @Suppress("DEPRECATION")
                    val pubDir = File(
                        Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS),
                        "MobileHub"
                    )
                    actualPath = File(pubDir, actualName).absolutePath
                }

                // Prefer direct filesystem path if our app can see it (needed for Flutter Image.file/existsSync),
                // otherwise return content:// URI directly.
                val effectivePath = if (File(actualPath).exists()) actualPath else uri.toString()
                try { src.delete() } catch (_: Exception) {}
                return mapOf(
                    "ok" to true,
                    "path" to effectivePath,
                    "contentUri" to uri.toString(),
                    "displayName" to actualName
                )
            } catch (e: Exception) {
                if (insertedUri != null) {
                    try { contentResolver.delete(insertedUri, null, null) } catch (_: Exception) {}
                }
                // Fall through to app-private Downloads fallback below
            } finally {
                val key = reservedKey
                if (key != null) {
                    synchronized(downloadSaveLock) { activePendingNames.remove(key) }
                }
            }
        } else {
            try {
                @Suppress("DEPRECATION")
                val pubDir = File(
                    Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS),
                    "MobileHub"
                )
                if (!pubDir.exists()) pubDir.mkdirs()
                val dst = uniqueDestFile(pubDir, cleanName)
                src.inputStream().use { input ->
                    FileOutputStream(dst).use { out ->
                        input.copyTo(out, 64 * 1024)
                    }
                }
                MediaScannerConnection.scanFile(this, arrayOf(dst.absolutePath), arrayOf(mime), null)
                try { src.delete() } catch (_: Exception) {}
                return mapOf(
                    "ok" to true,
                    "path" to dst.absolutePath,
                    "displayName" to dst.name
                )
            } catch (_: Exception) {
                // Fall through to app-private Downloads fallback below
            }
        }

        // Safe fallback: app-private Downloads/MobileHub
        return try {
            val dir = File(getExternalFilesDir(Environment.DIRECTORY_DOWNLOADS) ?: filesDir, "MobileHub").apply { mkdirs() }
            val dst = uniqueDestFile(dir, cleanName)
            src.inputStream().use { input ->
                FileOutputStream(dst).use { out ->
                    input.copyTo(out, 64 * 1024)
                }
            }
            try { src.delete() } catch (_: Exception) {}
            mapOf("ok" to true, "path" to dst.absolutePath, "displayName" to dst.name)
        } catch (e: Exception) {
            mapOf("ok" to false, "error" to "保存文件失败：${e.message}")
        }
    }

    private fun uniqueDestFile(dir: File, fileName: String): File {
        var candidate = File(dir, fileName)
        if (!candidate.exists()) return candidate
        val dot = fileName.lastIndexOf('.')
        val stem = if (dot > 0) fileName.substring(0, dot) else fileName
        val ext = if (dot > 0) fileName.substring(dot) else ""
        var i = 1
        while (candidate.exists() && i < 10000) {
            candidate = File(dir, "$stem($i)$ext")
            i++
        }
        return candidate
    }

    private fun openLocalFile(path: String, hintMime: String): Map<String, Any> {
        if (path.isBlank()) return mapOf("ok" to false, "error" to "文件路径为空")
        val uri: Uri
        val mime: String
        val label: String
        if (path.startsWith("content://")) {
            uri = Uri.parse(path)
            mime = if (hintMime.isNotBlank() && hintMime != "application/octet-stream") {
                hintMime
            } else {
                contentResolver.getType(uri) ?: "*/*"
            }
            label = queryDisplayName(uri) ?: "file"
        } else {
            val file = File(path)
            if (!file.exists() || !file.isFile) {
                return mapOf("ok" to false, "error" to "文件不存在或已被移除")
            }
            mime = resolveMimeType(file, hintMime)
            label = file.name
            uri = findMediaStoreDownloadUri(file.absolutePath) ?: try {
                FileProvider.getUriForFile(this, "${applicationContext.packageName}.fileprovider", file)
            } catch (e: Exception) {
                return mapOf("ok" to false, "error" to "无法授权访问该文件：${e.message}")
            }
        }
        val viewIntent = Intent(Intent.ACTION_VIEW).apply {
            setDataAndType(uri, mime)
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            clipData = ClipData.newRawUri(label, uri)
        }
        return try {
            startActivity(viewIntent)
            mapOf("ok" to true)
        } catch (_: ActivityNotFoundException) {
            try {
                val fallback = Intent(Intent.ACTION_VIEW).apply {
                    setDataAndType(uri, "*/*")
                    addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
                    addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                    clipData = ClipData.newRawUri(label, uri)
                }
                val chooser = Intent.createChooser(fallback, "选择打开方式")
                chooser.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                startActivity(chooser)
                mapOf("ok" to true)
            } catch (_: Exception) {
                mapOf("ok" to false, "error" to "手机上未找到可打开此类型文件的应用")
            }
        } catch (e: Exception) {
            mapOf("ok" to false, "error" to "打开文件失败：${e.message}")
        }
    }

    private fun shareLocalFile(path: String, hintMime: String): Map<String, Any> {
        if (path.isBlank()) return mapOf("ok" to false, "error" to "文件路径为空")
        val uri: Uri
        val mime: String
        val label: String
        if (path.startsWith("content://")) {
            uri = Uri.parse(path)
            mime = if (hintMime.isNotBlank() && hintMime != "application/octet-stream") {
                hintMime
            } else {
                contentResolver.getType(uri) ?: "*/*"
            }
            label = queryDisplayName(uri) ?: "file"
        } else {
            val file = File(path)
            if (!file.exists() || !file.isFile) {
                return mapOf("ok" to false, "error" to "文件不存在或已被移除")
            }
            mime = resolveMimeType(file, hintMime)
            label = file.name
            uri = findMediaStoreDownloadUri(file.absolutePath) ?: try {
                FileProvider.getUriForFile(this, "${applicationContext.packageName}.fileprovider", file)
            } catch (e: Exception) {
                return mapOf("ok" to false, "error" to "无法授权分享该文件：${e.message}")
            }
        }
        return try {
            val sendIntent = Intent(Intent.ACTION_SEND).apply {
                type = mime
                putExtra(Intent.EXTRA_STREAM, uri)
                putExtra(Intent.EXTRA_TITLE, label)
                addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
                clipData = ClipData.newRawUri(label, uri)
            }
            val chooser = Intent.createChooser(sendIntent, "用其他应用打开或分享")
            chooser.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            startActivity(chooser)
            mapOf("ok" to true)
        } catch (e: Exception) {
            mapOf("ok" to false, "error" to "分享文件失败：${e.message}")
        }
    }

    private fun openExternalUrl(url: String): Map<String, Any> {
        if (url.isBlank()) return mapOf("ok" to false, "error" to "链接为空")
        return try {
            val intent = Intent(Intent.ACTION_VIEW, Uri.parse(url)).apply {
                addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            }
            startActivity(intent)
            mapOf("ok" to true)
        } catch (e: Exception) {
            mapOf("ok" to false, "error" to "无法打开链接：${e.message}")
        }
    }

    private fun deleteLocalFile(path: String): Map<String, Any> {
        if (path.isBlank()) return mapOf("ok" to false, "error" to "文件路径为空")
        return try {
            if (path.startsWith("content://")) {
                val deleted = contentResolver.delete(Uri.parse(path), null, null)
                if (deleted > 0) mapOf("ok" to true)
                else mapOf("ok" to false, "error" to "文件已不存在或无权删除")
            } else {
                val file = File(path)
                var removed = false
                val mediaUri = findMediaStoreDownloadUri(file.absolutePath)
                if (mediaUri != null) {
                    try {
                        removed = contentResolver.delete(mediaUri, null, null) > 0
                    } catch (_: Exception) {}
                }
                if (file.exists()) {
                    removed = file.delete() || removed
                } else {
                    removed = true
                }
                if (removed || !file.exists()) {
                    mapOf("ok" to true)
                } else {
                    mapOf("ok" to false, "error" to "无法删除该文件（可能被占用或无权限）")
                }
            }
        } catch (e: Exception) {
            mapOf("ok" to false, "error" to "删除文件失败：${e.message}")
        }
    }

    private fun ensureRemoteImeView(): RemoteImeBridgeView {
        remoteImeView?.let { return it }
        val view = RemoteImeBridgeView(this) { kind, text, count ->
            runOnUiThread {
                methodChannel?.invokeMethod(
                    "onRemoteImeEvent",
                    mapOf("kind" to kind, "text" to text, "count" to count)
                )
            }
        }
        val root = findViewById<ViewGroup>(android.R.id.content)
        root.addView(view, ViewGroup.LayoutParams(1, 1))
        remoteImeView = view
        return view
    }

    private fun openNativeRemoteIme(): Boolean {
        return try {
            val view = ensureRemoteImeView()
            view.resetSession()
            view.requestFocus()
            val imm = getSystemService(Context.INPUT_METHOD_SERVICE) as InputMethodManager
            imm.restartInput(view)
            imm.showSoftInput(view, InputMethodManager.SHOW_IMPLICIT)
            view.postDelayed({
                if (view.hasFocus()) {
                    imm.showSoftInput(view, InputMethodManager.SHOW_IMPLICIT)
                }
            }, 70)
            true
        } catch (_: Exception) {
            false
        }
    }

    private fun closeNativeRemoteIme() {
        val view = remoteImeView ?: return
        try {
            val imm = getSystemService(Context.INPUT_METHOD_SERVICE) as InputMethodManager
            imm.hideSoftInputFromWindow(view.windowToken, 0)
        } catch (_: Exception) {}
        view.resetSession()
        view.clearFocus()
    }
}

/**
 * Direct native Android InputConnection host for remote desktop phone IME input.
 * Captures commitText, setComposingText, finishComposingText, deleteSurroundingText,
 * deleteSurroundingTextInCodePoints, sendKeyEvent(KEYCODE_DEL / KEYCODE_ENTER), and
 * performEditorAction straight from WeType / Sogou / Baidu / Xiaomi / Gboard with zero
 * Flutter TextInputPlugin echo corruption.
 */
private class RemoteImeBridgeView(
    context: Context,
    private val onEvent: (kind: String, text: String, count: Int) -> Unit,
) : View(context) {
    companion object {
        private const val ANCHOR_FULL = 32
        private const val ANCHOR_LOW = 8
    }

    private val localEditable: Editable = Editable.Factory.getInstance().newEditable("")
    private var anchorLen: Int = ANCHOR_FULL
    private var virtualSelStart: Int = ANCHOR_FULL
    private var virtualSelEnd: Int = ANCHOR_FULL
    private var batchDepth: Int = 0
    private var selectionDirtyInBatch: Boolean = false

    init {
        isFocusable = true
        isFocusableInTouchMode = true
        alpha = 0f
    }

    override fun onCheckIsTextEditor(): Boolean = true

    override fun onTouchEvent(event: MotionEvent?): Boolean = false

    fun resetSession() {
        BaseInputConnection.removeComposingSpans(localEditable)
        localEditable.clear()
        Selection.setSelection(localEditable, 0)
        anchorLen = ANCHOR_FULL
        virtualSelStart = ANCHOR_FULL
        virtualSelEnd = ANCHOR_FULL
        batchDepth = 0
        selectionDirtyInBatch = false
    }

    private fun anchorText(): String = " ".repeat(anchorLen)

    private fun fullVirtualText(): String = anchorText() + localEditable.toString()

    private fun currentVirtualSel(): Pair<Int, Int> {
        if (localEditable.isEmpty()) {
            return virtualSelStart.coerceIn(0, anchorLen) to virtualSelEnd.coerceIn(0, anchorLen)
        }
        val s = Selection.getSelectionStart(localEditable).coerceIn(0, localEditable.length)
        val e = Selection.getSelectionEnd(localEditable).coerceIn(0, localEditable.length)
        return (anchorLen + s) to (anchorLen + e)
    }

    private fun currentVirtualComposing(): Pair<Int, Int> {
        if (localEditable.isEmpty()) return -1 to -1
        val cs = BaseInputConnection.getComposingSpanStart(localEditable)
        val ce = BaseInputConnection.getComposingSpanEnd(localEditable)
        if (cs < 0 || ce < 0 || cs == ce) return -1 to -1
        return (anchorLen + cs) to (anchorLen + ce)
    }

    private fun notifySelection() {
        if (batchDepth > 0) {
            selectionDirtyInBatch = true
            return
        }
        val imm = context.getSystemService(Context.INPUT_METHOD_SERVICE) as? InputMethodManager ?: return
        val (s, e) = currentVirtualSel()
        val (cs, ce) = currentVirtualComposing()
        try {
            imm.updateSelection(this, s, e, cs, ce)
        } catch (_: Exception) {}
    }

    private fun consumeAnchorAndNotify(step: Int) {
        anchorLen = (anchorLen - step.coerceAtLeast(1)).coerceAtLeast(0)
        if (anchorLen <= ANCHOR_LOW) {
            anchorLen = ANCHOR_FULL
        }
        virtualSelStart = anchorLen
        virtualSelEnd = anchorLen
        notifySelection()
    }

    private fun deleteVirtualSelectionIfAny(): Int {
        if (localEditable.isNotEmpty() || virtualSelStart == virtualSelEnd) return 0
        val selCount = abs(virtualSelEnd - virtualSelStart).coerceAtLeast(1)
        // Guard against an IME selecting the entire dummy anchor buffer in one swipe/clear.
        val emitCount = if (selCount >= 8) 1 else selCount.coerceIn(1, 4)
        consumeAnchorAndNotify(emitCount)
        onEvent("backspace", "", emitCount)
        return emitCount
    }

    private fun handleKeyBackspace(repeatCount: Int) {
        val count = repeatCount.coerceAtLeast(1)
        if (localEditable.isEmpty()) {
            if (deleteVirtualSelectionIfAny() > 0) return
            val emitCount = if (count >= 8) 1 else count.coerceIn(1, 4)
            consumeAnchorAndNotify(emitCount)
            onEvent("backspace", "", emitCount)
            return
        }
        val prevLen = localEditable.length
        val toDel = min(prevLen, count)
        localEditable.delete((prevLen - toDel).coerceAtLeast(0), prevLen)
        val leftover = (count - toDel).coerceAtLeast(0)
        onEvent("composing", localEditable.toString(), 0)
        if (leftover > 0) {
            val emitCount = if (leftover >= 8) 1 else leftover.coerceIn(1, 4)
            consumeAnchorAndNotify(emitCount)
            onEvent("backspace", "", emitCount)
        } else {
            notifySelection()
        }
    }

    override fun onKeyDown(keyCode: Int, event: KeyEvent?): Boolean {
        if (keyCode == KeyEvent.KEYCODE_DEL) {
            handleKeyBackspace(1)
            return true
        }
        if (keyCode == KeyEvent.KEYCODE_ENTER || keyCode == KeyEvent.KEYCODE_NUMPAD_ENTER) {
            val remaining = localEditable.toString()
            resetSession()
            notifySelection()
            onEvent("enter", remaining, 0)
            return true
        }
        return super.onKeyDown(keyCode, event)
    }

    override fun onKeyMultiple(keyCode: Int, repeatCount: Int, event: KeyEvent?): Boolean {
        if (keyCode == KeyEvent.KEYCODE_DEL) {
            handleKeyBackspace(repeatCount.coerceAtLeast(1))
            return true
        }
        return super.onKeyMultiple(keyCode, repeatCount, event)
    }

    override fun onCreateInputConnection(outAttrs: EditorInfo): InputConnection {
        val (selStart, selEnd) = currentVirtualSel()
        outAttrs.inputType = InputType.TYPE_CLASS_TEXT
        outAttrs.imeOptions = EditorInfo.IME_ACTION_SEND or
            EditorInfo.IME_FLAG_NO_FULLSCREEN or
            EditorInfo.IME_FLAG_NO_EXTRACT_UI
        outAttrs.initialSelStart = selStart
        outAttrs.initialSelEnd = selEnd
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            outAttrs.setInitialSurroundingText(fullVirtualText())
        }

        return object : BaseInputConnection(this, true) {
            override fun getEditable(): Editable = localEditable

            override fun beginBatchEdit(): Boolean {
                batchDepth++
                return super.beginBatchEdit()
            }

            override fun endBatchEdit(): Boolean {
                val ok = super.endBatchEdit()
                if (batchDepth > 0) batchDepth--
                if (batchDepth == 0 && selectionDirtyInBatch) {
                    selectionDirtyInBatch = false
                    notifySelection()
                }
                return ok
            }

            override fun getTextBeforeCursor(n: Int, flags: Int): CharSequence {
                if (n <= 0) return ""
                val full = fullVirtualText()
                val (s, e) = currentVirtualSel()
                val cursor = min(s, e).coerceIn(0, full.length)
                val start = (cursor - n).coerceAtLeast(0)
                return full.substring(start, cursor)
            }

            override fun getTextAfterCursor(n: Int, flags: Int): CharSequence {
                if (n <= 0) return ""
                val full = fullVirtualText()
                val (s, e) = currentVirtualSel()
                val cursor = max(s, e).coerceIn(0, full.length)
                val end = (cursor + n).coerceAtMost(full.length)
                return full.substring(cursor, end)
            }

            override fun getSelectedText(flags: Int): CharSequence? {
                val full = fullVirtualText()
                val (s, e) = currentVirtualSel()
                if (s == e) return null
                val lo = min(s, e).coerceIn(0, full.length)
                val hi = max(s, e).coerceIn(0, full.length)
                return full.substring(lo, hi)
            }

            override fun getSurroundingText(beforeLength: Int, afterLength: Int, flags: Int): SurroundingText? {
                if (Build.VERSION.SDK_INT < Build.VERSION_CODES.S) {
                    return super.getSurroundingText(beforeLength, afterLength, flags)
                }
                val full = fullVirtualText()
                val (s, e) = currentVirtualSel()
                val lo = min(s, e).coerceIn(0, full.length)
                val hi = max(s, e).coerceIn(0, full.length)
                val start = (lo - beforeLength.coerceAtLeast(0)).coerceAtLeast(0)
                val end = (hi + afterLength.coerceAtLeast(0)).coerceAtMost(full.length)
                val slice = full.substring(start, end)
                return SurroundingText(slice, s - start, e - start, start)
            }

            override fun getExtractedText(request: ExtractedTextRequest?, flags: Int): ExtractedText {
                val full = fullVirtualText()
                val (s, e) = currentVirtualSel()
                return ExtractedText().apply {
                    text = full
                    startOffset = 0
                    partialStartOffset = -1
                    partialEndOffset = -1
                    selectionStart = s
                    selectionEnd = e
                }
            }

            override fun setSelection(start: Int, end: Int): Boolean {
                if (localEditable.isEmpty()) {
                    virtualSelStart = start.coerceIn(0, anchorLen)
                    virtualSelEnd = end.coerceIn(0, anchorLen)
                    notifySelection()
                    return true
                }
                val localStart = (start - anchorLen).coerceIn(0, localEditable.length)
                val localEnd = (end - anchorLen).coerceIn(0, localEditable.length)
                val ok = super.setSelection(localStart, localEnd)
                notifySelection()
                return ok
            }

            override fun setComposingRegion(start: Int, end: Int): Boolean {
                if (localEditable.isEmpty()) {
                    // Never pull dummy anchor spaces into composing state.
                    return true
                }
                val localStart = (start - anchorLen).coerceIn(0, localEditable.length)
                val localEnd = (end - anchorLen).coerceIn(0, localEditable.length)
                val ok = super.setComposingRegion(localStart, localEnd)
                notifySelection()
                return ok
            }

            override fun performContextMenuAction(id: Int): Boolean {
                if (id == android.R.id.selectAll && localEditable.isEmpty()) {
                    virtualSelStart = 0
                    virtualSelEnd = anchorLen
                    notifySelection()
                    return true
                }
                return super.performContextMenuAction(id)
            }

            override fun setComposingText(text: CharSequence?, newCursorPosition: Int): Boolean {
                if (localEditable.isEmpty()) {
                    if (text.isNullOrEmpty() && deleteVirtualSelectionIfAny() > 0) {
                        return true
                    }
                    virtualSelStart = anchorLen
                    virtualSelEnd = anchorLen
                }
                val ok = super.setComposingText(text, newCursorPosition)
                notifySelection()
                onEvent("composing", localEditable.toString(), 0)
                return ok
            }

            override fun commitText(text: CharSequence?, newCursorPosition: Int): Boolean {
                if (localEditable.isEmpty() && text.isNullOrEmpty()) {
                    deleteVirtualSelectionIfAny()
                    return true
                }
                if (localEditable.isEmpty()) {
                    virtualSelStart = anchorLen
                    virtualSelEnd = anchorLen
                    val committed = text?.toString() ?: ""
                    notifySelection()
                    onEvent("commit", committed, 0)
                    return true
                }
                val ok = super.commitText(text, newCursorPosition)
                val committed = localEditable.toString()
                resetSession()
                notifySelection()
                onEvent("commit", committed, 0)
                return ok
            }

            override fun finishComposingText(): Boolean {
                val existing = localEditable.toString()
                val ok = super.finishComposingText()
                resetSession()
                notifySelection()
                if (existing.isNotEmpty()) {
                    onEvent("finishComposing", existing, 0)
                }
                return ok
            }

            private fun handleDeleteBefore(beforeLength: Int, afterLength: Int): Boolean {
                if (localEditable.isEmpty()) {
                    if (deleteVirtualSelectionIfAny() > 0) return true
                    val delReq = beforeLength.coerceAtLeast(0)
                    if (delReq <= 0) return true
                    val emitCount = if (delReq >= 8) 1 else delReq.coerceIn(1, 4)
                    consumeAnchorAndNotify(emitCount)
                    onEvent("backspace", "", emitCount)
                    return true
                }
                val delReq = beforeLength.coerceAtLeast(1)
                val hadComposing = getComposingSpanStart(localEditable) != getComposingSpanEnd(localEditable)
                val prevLen = localEditable.length
                val ok = super.deleteSurroundingText(delReq, afterLength.coerceAtLeast(0))
                val actualDeleted = (prevLen - localEditable.length).coerceAtLeast(0)
                val leftover = (delReq - actualDeleted).coerceAtLeast(0)
                if (hadComposing) {
                    onEvent("composing", localEditable.toString(), 0)
                    if (leftover > 0) {
                        val emitCount = if (leftover >= 8) 1 else leftover.coerceIn(1, 4)
                        consumeAnchorAndNotify(emitCount)
                        onEvent("backspace", "", emitCount)
                    } else {
                        notifySelection()
                    }
                } else {
                    val emitCount = if (delReq >= 8) 1 else delReq.coerceIn(1, 4)
                    consumeAnchorAndNotify(emitCount)
                    onEvent("backspace", "", emitCount)
                }
                return ok
            }

            override fun deleteSurroundingText(beforeLength: Int, afterLength: Int): Boolean {
                return handleDeleteBefore(beforeLength, afterLength)
            }

            override fun deleteSurroundingTextInCodePoints(beforeLength: Int, afterLength: Int): Boolean {
                return handleDeleteBefore(beforeLength, afterLength)
            }

            override fun sendKeyEvent(event: KeyEvent): Boolean {
                if (event.keyCode == KeyEvent.KEYCODE_DEL) {
                    if (event.action == KeyEvent.ACTION_DOWN) {
                        handleDeleteBefore(1, 0)
                    } else if (event.action == KeyEvent.ACTION_MULTIPLE) {
                        handleDeleteBefore(event.repeatCount.coerceAtLeast(1), 0)
                    }
                    return true
                }
                if (event.keyCode == KeyEvent.KEYCODE_ENTER ||
                    event.keyCode == KeyEvent.KEYCODE_NUMPAD_ENTER) {
                    if (event.action == KeyEvent.ACTION_DOWN) {
                        val remaining = localEditable.toString()
                        resetSession()
                        notifySelection()
                        onEvent("enter", remaining, 0)
                    }
                    return true
                }
                return super.sendKeyEvent(event)
            }

            override fun performEditorAction(actionCode: Int): Boolean {
                val remaining = localEditable.toString()
                resetSession()
                notifySelection()
                onEvent("enter", remaining, 0)
                return true
            }
        }
    }
}
