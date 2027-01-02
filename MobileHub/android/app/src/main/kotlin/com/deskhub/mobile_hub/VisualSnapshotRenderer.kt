package com.deskhub.mobile_hub

import android.annotation.SuppressLint
import android.app.Activity
import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.Color
import android.os.Handler
import android.os.Looper
import android.view.View
import android.view.ViewGroup
import android.webkit.JavascriptInterface
import android.webkit.WebResourceRequest
import android.webkit.WebSettings
import android.webkit.WebView
import android.webkit.WebViewClient
import android.widget.FrameLayout
import io.flutter.plugin.common.MethodChannel
import java.io.ByteArrayOutputStream
import java.util.ArrayDeque
import java.util.concurrent.Executors
import kotlin.math.min
import kotlin.math.roundToInt

/**
 * Headless offscreen WebView renderer that snapshots inline `::orca-visual` HTML pages into crisp
 * PNG bitmaps. Keeping inline chat previews as pure Flutter images eliminates Android PlatformView
 * scroll-desync jitter and touch-arena blocking inside the chat ListView, while tapping opens the
 * full-speed interactive fullscreen WebView.
 */
@SuppressLint("SetJavaScriptEnabled", "AddJavascriptInterface")
class VisualSnapshotRenderer(
    private val activity: Activity
) {
    private data class Request(
        val token: Long,
        val html: String,
        val themeCss: String,
        val bgHex: String,
        val viewportWidthCss: Int,
        val maxHeightCss: Int,
        val layoutMode: String,
        val result: MethodChannel.Result
    )

    private val mainHandler = Handler(Looper.getMainLooper())
    private val encodeExecutor = Executors.newSingleThreadExecutor()
    private val queue = ArrayDeque<Request>()

    private var hostContainer: FrameLayout? = null
    private var webView: WebView? = null
    private var activeReq: Request? = null
    private var activeToken: Long = 0L
    private var nextToken: Long = 1L
    private var timeoutRunnable: Runnable? = null
    private var idlePauseRunnable: Runnable? = null
    private var disposed = false

    fun render(
        html: String,
        themeCss: String,
        bgHex: String,
        viewportWidthCss: Int,
        maxHeightCss: Int,
        layoutMode: String,
        result: MethodChannel.Result
    ) {
        if (disposed) {
            result.success(mapOf("ok" to false, "error" to "renderer disposed"))
            return
        }
        val req = Request(
            token = nextToken++,
            html = html,
            themeCss = themeCss,
            bgHex = bgHex.ifBlank { "#FFFFFF" },
            viewportWidthCss = viewportWidthCss.coerceIn(220, 1080),
            maxHeightCss = maxHeightCss.coerceIn(160, 640),
            layoutMode = VisualDocumentBuilder.sanitizeLayoutMode(layoutMode),
            result = result
        )
        queue.addLast(req)
        if (activeReq == null) {
            processNext()
        }
    }

    private fun ensureWebView(): WebView {
        webView?.let { return it }

        val wv = WebView(activity)
        wv.isVerticalScrollBarEnabled = false
        wv.isHorizontalScrollBarEnabled = false
        wv.isClickable = false
        wv.isFocusable = false
        wv.overScrollMode = View.OVER_SCROLL_NEVER

        val s = wv.settings
        s.javaScriptEnabled = true
        s.domStorageEnabled = false
        s.databaseEnabled = false
        s.allowFileAccess = false
        s.allowContentAccess = false
        @Suppress("DEPRECATION")
        s.allowFileAccessFromFileURLs = false
        @Suppress("DEPRECATION")
        s.allowUniversalAccessFromFileURLs = false
        s.blockNetworkLoads = true
        s.mixedContentMode = WebSettings.MIXED_CONTENT_NEVER_ALLOW
        s.setSupportZoom(false)
        s.builtInZoomControls = false
        s.displayZoomControls = false
        s.useWideViewPort = true
        s.loadWithOverviewMode = true
        s.textZoom = 100

        wv.webViewClient = object : WebViewClient() {
            override fun shouldOverrideUrlLoading(view: WebView?, request: WebResourceRequest?): Boolean = true

            override fun onPageFinished(view: WebView?, url: String?) {
                val req = activeReq ?: return
                val tok = req.token
                // Fallback if page JS fails to call postSnapshotReady
                mainHandler.postDelayed({
                    if (!disposed && activeToken == tok && activeReq != null) {
                        captureActive(
                            req = req,
                            autoNeeded = false,
                            isWide = false,
                            contentWidthCss = req.viewportWidthCss,
                            contentHeightCss = req.maxHeightCss,
                            fullHeightCss = req.maxHeightCss,
                            viewportWidthCss = req.viewportWidthCss,
                            mode = req.layoutMode
                        )
                    }
                }, 1100L)
            }
        }

        wv.addJavascriptInterface(object {
            @JavascriptInterface
            fun postSnapshotReady(
                autoNeeded: Boolean,
                isWide: Boolean,
                contentWidthCss: Int,
                contentHeightCss: Int,
                viewportWidthCss: Int,
                mode: String
            ) {
                val tok = activeToken
                mainHandler.post {
                    val req = activeReq
                    if (disposed || req == null || req.token != tok) return@post
                    captureActive(
                        req = req,
                        autoNeeded = autoNeeded,
                        isWide = isWide,
                        contentWidthCss = contentWidthCss,
                        contentHeightCss = contentHeightCss,
                        fullHeightCss = contentHeightCss,
                        viewportWidthCss = viewportWidthCss,
                        mode = VisualDocumentBuilder.sanitizeLayoutMode(mode)
                    )
                }
            }
        }, "OrcaVisualBridge")

        // Attach offscreen to Activity's decorView so Chromium runs full layout & paint pipeline.
        val host = FrameLayout(activity).apply {
            translationX = -20000f
            isClickable = false
            isFocusable = false
            importantForAccessibility = View.IMPORTANT_FOR_ACCESSIBILITY_NO_HIDE_DESCENDANTS
            addView(wv, FrameLayout.LayoutParams(900, 900))
        }
        val decor = activity.window?.decorView as? ViewGroup
        decor?.addView(
            host,
            ViewGroup.LayoutParams(
                ViewGroup.LayoutParams.WRAP_CONTENT,
                ViewGroup.LayoutParams.WRAP_CONTENT
            )
        )
        hostContainer = host
        webView = wv
        return wv
    }

    private fun resizeOffscreenWebView(wv: WebView, widthPx: Int, heightPx: Int) {
        val lp = wv.layoutParams
        if (lp == null || lp.width != widthPx || lp.height != heightPx) {
            wv.layoutParams = FrameLayout.LayoutParams(widthPx, heightPx)
        }
        val wSpec = View.MeasureSpec.makeMeasureSpec(widthPx, View.MeasureSpec.EXACTLY)
        val hSpec = View.MeasureSpec.makeMeasureSpec(heightPx, View.MeasureSpec.EXACTLY)
        wv.measure(wSpec, hSpec)
        wv.layout(0, 0, widthPx, heightPx)
    }

    private fun processNext() {
        if (disposed) return
        val req = queue.pollFirst() ?: return
        idlePauseRunnable?.let { mainHandler.removeCallbacks(it) }
        idlePauseRunnable = null
        activeReq = req
        activeToken = req.token

        val watchdog = Runnable {
            if (!disposed && activeToken == req.token && activeReq != null) {
                finishRequest(req, mapOf("ok" to false, "error" to "snapshot timeout"))
            }
        }
        timeoutRunnable = watchdog
        mainHandler.postDelayed(watchdog, 4500L)

        try {
            val wv = ensureWebView()
            try { wv.onResume() } catch (_: Throwable) {}
            val density = activity.resources.displayMetrics.density.coerceIn(1f, 4f)
            val initW = (req.viewportWidthCss * density).roundToInt().coerceAtLeast(1)
            val initH = (req.maxHeightCss * density).roundToInt().coerceAtLeast(1)
            resizeOffscreenWebView(wv, initW, initH)
            try {
                wv.setBackgroundColor(Color.parseColor(req.bgHex))
            } catch (_: Throwable) {
                wv.setBackgroundColor(Color.WHITE)
            }
            wv.scrollTo(0, 0)
            val wrapped = VisualDocumentBuilder.buildWrappedDocument(
                rawHtml = req.html,
                themeCss = req.themeCss,
                bgHex = req.bgHex,
                pad = "10px",
                initialLayoutMode = req.layoutMode,
                snapshotMode = true,
                showVerticalScrollbar = false
            )
            wv.loadDataWithBaseURL(
                "https://orca-visual.local/",
                wrapped,
                "text/html",
                "UTF-8",
                null
            )
        } catch (t: Throwable) {
            finishRequest(req, mapOf("ok" to false, "error" to (t.message ?: "render error")))
        }
    }

    private fun captureActive(
        req: Request,
        autoNeeded: Boolean,
        isWide: Boolean,
        contentWidthCss: Int,
        contentHeightCss: Int,
        fullHeightCss: Int,
        viewportWidthCss: Int,
        mode: String
    ) {
        if (disposed || activeToken != req.token) return
        // Claim this token so fallback timers don't double-capture
        activeToken = -1L

        val wv = webView
        if (wv == null) {
            finishRequest(req, mapOf("ok" to false, "error" to "no webview"))
            return
        }

        val density = activity.resources.displayMetrics.density.coerceIn(1f, 4f)
        val effViewportW = viewportWidthCss.coerceAtLeast(req.viewportWidthCss)
        val capWcss = if (isWide) {
            contentWidthCss.coerceIn(effViewportW, 1080)
        } else {
            effViewportW
        }
        val capHcss = contentHeightCss.coerceIn(140, req.maxHeightCss)
        val viewWpx = (capWcss * density).roundToInt().coerceAtLeast(1)
        val viewHpx = (capHcss * density).roundToInt().coerceAtLeast(1)

        val needsResize = wv.width != viewWpx || wv.height != viewHpx
        if (needsResize) {
            resizeOffscreenWebView(wv, viewWpx, viewHpx)
        }
        wv.scrollTo(0, 0)

        val drawTask = Runnable {
            if (disposed || activeReq?.token != req.token) return@Runnable
            try {
                val outDpr = min(density, 2.0f)
                val scale = outDpr / density
                val bmpW = (capWcss * outDpr).roundToInt().coerceIn(1, 2200)
                val bmpH = (capHcss * outDpr).roundToInt().coerceIn(1, 1400)
                val bmp = Bitmap.createBitmap(bmpW, bmpH, Bitmap.Config.ARGB_8888)
                val canvas = Canvas(bmp)
                try {
                    canvas.drawColor(Color.parseColor(req.bgHex))
                } catch (_: Throwable) {
                    canvas.drawColor(Color.WHITE)
                }
                canvas.save()
                canvas.scale(scale, scale)
                wv.draw(canvas)
                canvas.restore()

                encodeExecutor.execute {
                    val pngBytes = try {
                        val out = ByteArrayOutputStream(32 * 1024)
                        bmp.compress(Bitmap.CompressFormat.PNG, 100, out)
                        out.toByteArray()
                    } catch (_: Throwable) {
                        null
                    } finally {
                        bmp.recycle()
                    }
                    mainHandler.post {
                        if (pngBytes != null && pngBytes.isNotEmpty()) {
                            finishRequest(
                                req,
                                mapOf(
                                    "ok" to true,
                                    "png" to pngBytes,
                                    "autoNeeded" to autoNeeded,
                                    "isWide" to (isWide && capWcss > effViewportW + 6),
                                    "contentWidth" to capWcss,
                                    "contentHeight" to capHcss,
                                    "fullHeight" to fullHeightCss.coerceAtLeast(capHcss),
                                    "viewportWidth" to effViewportW,
                                    "mode" to mode
                                )
                            )
                        } else {
                            finishRequest(req, mapOf("ok" to false, "error" to "encode failed"))
                        }
                    }
                }
            } catch (t: Throwable) {
                finishRequest(req, mapOf("ok" to false, "error" to (t.message ?: "draw failed")))
            }
        }

        val settleDelay = if (needsResize) 110L else 50L
        try {
            wv.postVisualStateCallback(req.token, object : WebView.VisualStateCallback() {
                override fun onComplete(requestId: Long) {
                    mainHandler.postDelayed(drawTask, settleDelay)
                }
            })
        } catch (_: Throwable) {
            mainHandler.postDelayed(drawTask, settleDelay + 40L)
        }
    }

    private fun finishRequest(req: Request, payload: Map<String, Any?>) {
        timeoutRunnable?.let { mainHandler.removeCallbacks(it) }
        timeoutRunnable = null
        if (activeReq?.token == req.token) {
            activeReq = null
            activeToken = 0L
        }
        try {
            req.result.success(payload)
        } catch (_: Throwable) {}
        if (!disposed) {
            if (queue.isNotEmpty()) {
                processNext()
            } else {
                scheduleIdlePause()
            }
        }
    }

    private fun scheduleIdlePause() {
        idlePauseRunnable?.let { mainHandler.removeCallbacks(it) }
        val task = Runnable {
            idlePauseRunnable = null
            if (disposed || activeReq != null || queue.isNotEmpty()) return@Runnable
            try {
                webView?.stopLoading()
                webView?.loadUrl("about:blank")
                webView?.onPause()
            } catch (_: Throwable) {}
        }
        idlePauseRunnable = task
        mainHandler.postDelayed(task, 1500L)
    }

    fun dispose() {
        disposed = true
        idlePauseRunnable?.let { mainHandler.removeCallbacks(it) }
        idlePauseRunnable = null
        timeoutRunnable?.let { mainHandler.removeCallbacks(it) }
        timeoutRunnable = null
        while (queue.isNotEmpty()) {
            val pending = queue.pollFirst() ?: break
            try {
                pending.result.success(mapOf("ok" to false, "error" to "disposed"))
            } catch (_: Throwable) {}
        }
        activeReq?.let {
            try {
                it.result.success(mapOf("ok" to false, "error" to "disposed"))
            } catch (_: Throwable) {}
        }
        activeReq = null
        try {
            webView?.stopLoading()
            webView?.removeJavascriptInterface("OrcaVisualBridge")
            webView?.loadUrl("about:blank")
            webView?.destroy()
        } catch (_: Throwable) {}
        webView = null
        try {
            val host = hostContainer
            if (host != null) {
                (host.parent as? ViewGroup)?.removeView(host)
            }
        } catch (_: Throwable) {}
        hostContainer = null
        try {
            encodeExecutor.shutdownNow()
        } catch (_: Throwable) {}
    }
}
