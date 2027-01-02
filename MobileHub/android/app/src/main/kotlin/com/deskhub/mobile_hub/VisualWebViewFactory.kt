package com.deskhub.mobile_hub

import android.annotation.SuppressLint
import android.content.Context
import android.graphics.Color
import android.os.Handler
import android.os.Looper
import android.view.MotionEvent
import android.view.View
import android.webkit.JavascriptInterface
import android.webkit.WebResourceRequest
import android.webkit.WebSettings
import android.webkit.WebView
import android.webkit.WebViewClient
import io.flutter.plugin.common.BinaryMessenger
import io.flutter.plugin.common.MethodCall
import io.flutter.plugin.common.MethodChannel
import io.flutter.plugin.common.StandardMessageCodec
import io.flutter.plugin.platform.PlatformView
import io.flutter.plugin.platform.PlatformViewFactory

internal object VisualDocumentBuilder {
    fun sanitizeLayoutMode(raw: String?): String = when (raw) {
        "wide", "fit" -> raw
        else -> "auto"
    }

    fun buildThemeCssBody(
        themeCss: String,
        pad: String,
        bg: String,
        showVerticalScrollbar: Boolean,
        standaloneDoc: Boolean = false
    ): String {
        val vBar = if (showVerticalScrollbar) {
            """
            html::-webkit-scrollbar:vertical {
              width: 4px;
            }
            html::-webkit-scrollbar-thumb:vertical {
              background: rgba(100, 116, 139, 0.36);
              border-radius: 999px;
            }
            """.trimIndent()
        } else {
            """
            html::-webkit-scrollbar {
              display: none !important;
              width: 0 !important;
              height: 0 !important;
            }
            """.trimIndent()
        }
        if (standaloneDoc) {
            // Standalone HTML prototypes (e.g. CertManager-Preview.html) define their own full-bleed layout and theme.
            return """
                $themeCss
                html {
                  overflow-x: auto;
                  overflow-y: auto;
                  -webkit-overflow-scrolling: touch;
                }
                body {
                  -webkit-tap-highlight-color: transparent;
                }
                html::-webkit-scrollbar-track {
                  background: transparent;
                }
                $vBar
            """.trimIndent()
        }
        return """
            $themeCss
            html {
              margin: 0 !important;
              padding: 0 !important;
              background: $bg !important;
              overflow-x: auto;
              overflow-y: auto;
              -webkit-overflow-scrolling: touch;
            }
            body {
              margin: 0 !important;
              padding: $pad !important;
              background: $bg !important;
              overflow-x: visible;
              box-sizing: border-box;
              -webkit-tap-highlight-color: transparent;
            }
            html::-webkit-scrollbar-track {
              background: transparent;
            }
            $vBar
        """.trimIndent()
    }

    fun buildWrappedDocument(
        rawHtml: String,
        themeCss: String,
        bgHex: String,
        pad: String,
        initialLayoutMode: String,
        snapshotMode: Boolean,
        showVerticalScrollbar: Boolean
    ): String {
        val isStandaloneDoc = Regex("""<(?:!doctype|html)\b""", RegexOption.IGNORE_CASE).containsMatchIn(rawHtml)
        val hasViewport = Regex("""<meta\b[^>]*\bname\s*=\s*["']?viewport["']?""", RegexOption.IGNORE_CASE)
            .containsMatchIn(rawHtml)
        val viewportMeta = if (hasViewport) {
            ""
        } else {
            """<meta name="viewport" content="width=device-width, initial-scale=1.0">"""
        }

        val styleTag = """
            $viewportMeta
            <style id="mobilehub-orca-theme">
            ${buildThemeCssBody(themeCss, pad, bgHex, showVerticalScrollbar, standaloneDoc = isStandaloneDoc)}
            </style>
            <style id="mobilehub-layout-mode"></style>
        """.trimIndent()

        val snapFlag = if (snapshotMode) "true" else "false"
        val bridgeScript = """
            <script>
            (function() {
              var mode = '$initialLayoutMode';
              var snapshotMode = $snapFlag;
              var snapshotSent = false;
              var lastH = 0;
              var lastLayoutKey = '';
              var lastProbeSig = '';
              var applying = false;
              var resizeTimer = null;
              var SKIP_TAGS = {
                SCRIPT: 1, STYLE: 1, META: 1, LINK: 1, HEAD: 1, TITLE: 1, NOSCRIPT: 1,
                BR: 1, HR: 1, STRONG: 1, EM: 1, B: 1, I: 1, U: 1, SMALL: 1, CODE: 1, SUP: 1, SUB: 1,
                PATH: 1, CIRCLE: 1, RECT: 1, LINE: 1, POLYGON: 1, POLYLINE: 1, G: 1, DEFS: 1, STOP: 1
              };

              function getViewportWidth() {
                return Math.max(
                  window.innerWidth || 0,
                  document.documentElement ? document.documentElement.clientWidth : 0
                );
              }

              function setWideWidth(widthPx) {
                var el = document.getElementById('mobilehub-layout-mode');
                if (!el) return;
                if (widthPx > 0) {
                  el.textContent =
                    'html{overflow-x:auto!important;}' +
                    'body{min-width:' + widthPx + 'px!important;width:' + widthPx + 'px!important;box-sizing:border-box!important;}';
                } else {
                  el.textContent = '';
                }
              }

              function hasDescendantTextOverflow(root) {
                if (root.scrollWidth > root.clientWidth + 16) return true;
                var q = root.children;
                var limit = Math.min(q.length, 10);
                for (var i = 0; i < limit; i++) {
                  var c = q[i];
                  if (c.clientWidth > 0 && c.scrollWidth > c.clientWidth + 16) return true;
                  var gc = c.children;
                  for (var j = 0; j < Math.min(gc.length, 6); j++) {
                    if (gc[j].clientWidth > 0 && gc[j].scrollWidth > gc[j].clientWidth + 16) return true;
                  }
                }
                return false;
              }

              function detectSqueeze(refWidth) {
                var docEl = document.documentElement;
                var body = document.body;
                if (!docEl || !body) return false;

                if (docEl.scrollWidth > refWidth + 18) return true;

                var nodes = body.getElementsByTagName('*');
                var maxNodes = Math.min(nodes.length, 280);
                for (var i = 0; i < maxNodes; i++) {
                  var el = nodes[i];
                  if (SKIP_TAGS[el.tagName]) continue;
                  var cs = window.getComputedStyle(el);
                  if (!cs || cs.display === 'none' || cs.visibility === 'hidden') continue;

                  var ox = cs.overflowX;
                  if (ox !== 'auto' && ox !== 'scroll' && el.clientWidth > 0 && el.scrollWidth > el.clientWidth + 14) {
                    var isNormalEllipsisLeaf =
                      el.children.length === 0 &&
                      cs.whiteSpace === 'nowrap' &&
                      cs.textOverflow === 'ellipsis' &&
                      el.clientWidth >= 72;
                    if (!isNormalEllipsisLeaf) return true;
                  }

                  if ((cs.display === 'flex' || cs.display === 'inline-flex') &&
                      cs.flexDirection === 'row' &&
                      cs.flexWrap === 'nowrap') {
                    var children = el.children;
                    if (children.length >= 2) {
                      var prevRect = null;
                      for (var k = 0; k < children.length; k++) {
                        var ch = children[k];
                        var ccs = window.getComputedStyle(ch);
                        if (!ccs || ccs.display === 'none' || ccs.position === 'absolute' || ccs.position === 'fixed') continue;
                        var rect = ch.getBoundingClientRect();

                        var grow = parseFloat(ccs.flexGrow) || 0;
                        if (grow > 0) {
                          var txt = (ch.textContent || '').trim();
                          if (txt.length >= 2) {
                            if (rect.width < 48) return true;
                            if (rect.width < 112 && hasDescendantTextOverflow(ch)) return true;
                          }
                        }

                        if (prevRect && prevRect.width > 1 && rect.width > 1) {
                          var ml = parseFloat(ccs.marginLeft) || 0;
                          if (ml >= -1 && prevRect.right > rect.left + 3) return true;
                        }
                        if (rect.width > 1) prevRect = rect;
                      }
                    }
                  }
                }
                return false;
              }

              function measureHeight() {
                return Math.ceil(Math.max(
                  document.body ? document.body.scrollHeight : 0,
                  document.documentElement ? document.documentElement.scrollHeight : 0
                ));
              }

              function sendHeight(force) {
                try {
                  var h = measureHeight();
                  if (h > 0 && (force || h !== lastH) && window.OrcaVisualBridge && window.OrcaVisualBridge.postHeight) {
                    lastH = h;
                    window.OrcaVisualBridge.postHeight(h);
                  }
                } catch (e) {}
              }

              function applyLayout(resetScroll, forceReprobe) {
                if (applying) return;
                var vw = getViewportWidth();
                if (vw <= 0 || !document.body) return;
                var nodeCount = document.body.getElementsByTagName('*').length;
                var probeSig = Math.round(vw) + ':' + nodeCount + ':' + mode;
                if (!forceReprobe && probeSig === lastProbeSig) {
                  sendHeight(false);
                  return;
                }
                applying = true;
                try {
                  lastProbeSig = probeSig;

                  setWideWidth(0);
                  void document.body.offsetWidth;
                  var naturalScrollW = Math.ceil(document.documentElement.scrollWidth || vw);
                  var naturalSqueezed = detectSqueeze(vw);

                  var appliedW = 0;
                  if (mode === 'fit') {
                    appliedW = 0;
                  } else if (mode === 'wide' || (mode === 'auto' && naturalSqueezed)) {
                    var minFloor = mode === 'wide' ? Math.max(vw + 120, 720) : Math.max(vw + 48, 480);
                    var rawNeed = Math.ceil(naturalScrollW + 16);
                    var pool = [rawNeed, 640, 760, 880, 960];
                    var candidates = [];
                    for (var i = 0; i < pool.length; i++) {
                      var w = pool[i];
                      if (w >= minFloor && w <= 1040 && candidates.indexOf(w) < 0) {
                        candidates.push(w);
                      }
                    }
                    candidates.sort(function(a, b) { return a - b; });

                    if (candidates.length > 0) {
                      appliedW = candidates[candidates.length - 1];
                      for (var j = 0; j < candidates.length; j++) {
                        var cand = candidates[j];
                        setWideWidth(cand);
                        void document.body.offsetWidth;
                        if (!detectSqueeze(cand)) {
                          appliedW = cand;
                          break;
                        }
                      }
                      setWideWidth(appliedW);
                      void document.body.offsetWidth;
                      var finalNeed = Math.ceil(document.documentElement.scrollWidth || appliedW);
                      if (finalNeed > appliedW + 16 && finalNeed <= 1160) {
                        appliedW = finalNeed;
                        setWideWidth(appliedW);
                        void document.body.offsetWidth;
                      }
                    }
                  }

                  var finalScrollW = Math.ceil(Math.max(
                    document.documentElement ? document.documentElement.scrollWidth : vw,
                    document.body ? document.body.scrollWidth : vw
                  ));
                  var finalH = measureHeight();
                  var isWideNow = appliedW > 0 || finalScrollW > vw + 12;

                  if (resetScroll) {
                    try { window.scrollTo(0, window.scrollY || 0); } catch (e) {}
                  }

                  if (snapshotMode) {
                    if (!snapshotSent && window.OrcaVisualBridge && window.OrcaVisualBridge.postSnapshotReady) {
                      snapshotSent = true;
                      window.OrcaVisualBridge.postSnapshotReady(
                        !!naturalSqueezed,
                        !!isWideNow,
                        finalScrollW,
                        finalH,
                        Math.ceil(vw),
                        mode
                      );
                    }
                  } else {
                    var layoutKey = [naturalSqueezed ? 1 : 0, isWideNow ? 1 : 0, finalScrollW, vw, mode].join(':');
                    if (layoutKey !== lastLayoutKey && window.OrcaVisualBridge && window.OrcaVisualBridge.postLayoutState) {
                      lastLayoutKey = layoutKey;
                      window.OrcaVisualBridge.postLayoutState(
                        !!naturalSqueezed,
                        !!isWideNow,
                        finalScrollW,
                        Math.ceil(vw),
                        mode
                      );
                    }
                    sendHeight(true);
                    if (typeof requestAnimationFrame === 'function') {
                      requestAnimationFrame(function() { sendHeight(false); });
                    }
                  }
                } catch (e) {
                  if (snapshotMode && !snapshotSent && window.OrcaVisualBridge && window.OrcaVisualBridge.postSnapshotReady) {
                    snapshotSent = true;
                    window.OrcaVisualBridge.postSnapshotReady(false, false, Math.ceil(vw || 340), measureHeight() || 300, Math.ceil(vw || 340), mode);
                  } else {
                    sendHeight(false);
                  }
                } finally {
                  applying = false;
                }
              }

              window.__mobilehubSetLayoutMode = function(nextMode) {
                mode = (nextMode === 'wide' || nextMode === 'fit') ? nextMode : 'auto';
                lastLayoutKey = '';
                lastProbeSig = '';
                applyLayout(true, true);
              };

              if (!snapshotMode) {
                window.addEventListener('resize', function() {
                  if (resizeTimer) clearTimeout(resizeTimer);
                  resizeTimer = setTimeout(function() { applyLayout(false, true); }, 120);
                });
                if (typeof ResizeObserver !== 'undefined') {
                  try {
                    new ResizeObserver(function() {
                      if (!applying) sendHeight(false);
                    }).observe(document.documentElement);
                  } catch (e) {}
                }
              }

              window.addEventListener('load', function() {
                if (typeof requestAnimationFrame === 'function') {
                  requestAnimationFrame(function() { applyLayout(false, false); });
                } else {
                  applyLayout(false, false);
                }
                if (!snapshotMode) {
                  setTimeout(function() { applyLayout(false, false); }, 280);
                }
              });
              setTimeout(function() { applyLayout(false, false); }, snapshotMode ? 180 : 120);
            })();
            </script>
        """.trimIndent()

        val headIdx = rawHtml.indexOf("</head>", ignoreCase = true)
        val withTheme = if (headIdx >= 0) {
            rawHtml.substring(0, headIdx) + styleTag + rawHtml.substring(headIdx)
        } else {
            val bodyOpenMatch = Regex("""<body\b""", RegexOption.IGNORE_CASE).find(rawHtml)
            if (bodyOpenMatch != null) {
                rawHtml.substring(0, bodyOpenMatch.range.first) + styleTag + rawHtml.substring(bodyOpenMatch.range.first)
            } else {
                val htmlOpenMatch = Regex("""<html\b[^>]*>""", RegexOption.IGNORE_CASE).find(rawHtml)
                if (htmlOpenMatch != null) {
                    val afterHtml = htmlOpenMatch.range.last + 1
                    rawHtml.substring(0, afterHtml) + styleTag + rawHtml.substring(afterHtml)
                } else {
                    styleTag + rawHtml
                }
            }
        }
        val bodyIdx = withTheme.lastIndexOf("</body>", ignoreCase = true)
        return if (bodyIdx >= 0) {
            withTheme.substring(0, bodyIdx) + bridgeScript + withTheme.substring(bodyIdx)
        } else {
            withTheme + bridgeScript
        }
    }
}

class VisualWebViewFactory(
    private val messenger: BinaryMessenger
) : PlatformViewFactory(StandardMessageCodec.INSTANCE) {

    override fun create(context: Context, viewId: Int, args: Any?): PlatformView {
        @Suppress("UNCHECKED_CAST")
        val params = (args as? Map<String, Any?>) ?: emptyMap()
        return VisualWebViewPlatformView(context, messenger, viewId, params)
    }
}

@SuppressLint("SetJavaScriptEnabled", "AddJavascriptInterface")
private class VisualWebViewPlatformView(
    context: Context,
    messenger: BinaryMessenger,
    viewId: Int,
    params: Map<String, Any?>
) : PlatformView, MethodChannel.MethodCallHandler {

    private val mainHandler = Handler(Looper.getMainLooper())
    private val channel = MethodChannel(messenger, "com.deskhub.mobile_hub/visual_webview_$viewId")
    private val fullscreen = params["fullscreen"] == true
    private var bgHex = (params["bgHex"] as? String) ?: "#FFFFFF"
    private val initialLayoutMode = VisualDocumentBuilder.sanitizeLayoutMode(params["layoutMode"] as? String)
    private var disposed = false

    private val webView: WebView = object : WebView(context) {
        override fun onTouchEvent(event: MotionEvent): Boolean {
            if (fullscreen) {
                parent?.requestDisallowInterceptTouchEvent(true)
            }
            return super.onTouchEvent(event)
        }
    }

    init {
        channel.setMethodCallHandler(this)
        applyNativeBackground(bgHex)
        webView.isVerticalScrollBarEnabled = fullscreen
        webView.isHorizontalScrollBarEnabled = true
        webView.scrollBarStyle = View.SCROLLBARS_INSIDE_OVERLAY
        webView.isScrollbarFadingEnabled = true
        webView.overScrollMode = View.OVER_SCROLL_IF_CONTENT_SCROLLS

        val s = webView.settings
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
        s.setSupportZoom(fullscreen)
        s.builtInZoomControls = fullscreen
        s.displayZoomControls = false
        s.useWideViewPort = true
        s.loadWithOverviewMode = true
        s.textZoom = 100

        webView.webViewClient = object : WebViewClient() {
            override fun shouldOverrideUrlLoading(view: WebView?, request: WebResourceRequest?): Boolean {
                // Keep all inline visuals strictly sandboxed.
                return true
            }
        }

        webView.addJavascriptInterface(object {
            @JavascriptInterface
            fun postHeight(heightCssPx: Int) {
                if (disposed || heightCssPx <= 0) return
                mainHandler.post {
                    if (!disposed) {
                        channel.invokeMethod("onHeightChanged", heightCssPx)
                    }
                }
            }

            @JavascriptInterface
            fun postLayoutState(
                autoNeeded: Boolean,
                isWide: Boolean,
                contentWidth: Int,
                viewportWidth: Int,
                mode: String
            ) {
                if (disposed) return
                mainHandler.post {
                    if (!disposed) {
                        channel.invokeMethod(
                            "onLayoutChanged",
                            mapOf(
                                "autoNeeded" to autoNeeded,
                                "isWide" to isWide,
                                "contentWidth" to contentWidth,
                                "viewportWidth" to viewportWidth,
                                "mode" to VisualDocumentBuilder.sanitizeLayoutMode(mode)
                            )
                        )
                    }
                }
            }
        }, "OrcaVisualBridge")

        val rawHtml = params["html"] as? String ?: ""
        val themeCss = params["themeCss"] as? String ?: ""
        loadVisualHtml(rawHtml, themeCss)
    }

    private fun applyNativeBackground(hex: String) {
        try {
            webView.setBackgroundColor(Color.parseColor(hex))
        } catch (_: Throwable) {
            webView.setBackgroundColor(Color.WHITE)
        }
    }

    private fun loadVisualHtml(rawHtml: String, themeCss: String) {
        val pad = if (fullscreen) "14px" else "10px"
        val wrapped = VisualDocumentBuilder.buildWrappedDocument(
            rawHtml = rawHtml,
            themeCss = themeCss,
            bgHex = bgHex,
            pad = pad,
            initialLayoutMode = initialLayoutMode,
            snapshotMode = false,
            showVerticalScrollbar = fullscreen
        )
        webView.loadDataWithBaseURL(
            "https://orca-visual.local/",
            wrapped,
            "text/html",
            "UTF-8",
            null
        )
    }

    override fun onMethodCall(call: MethodCall, result: MethodChannel.Result) {
        if (disposed) {
            result.success(null)
            return
        }
        when (call.method) {
            "updateTheme" -> {
                val css = call.argument<String>("themeCss") ?: ""
                val newBg = call.argument<String>("bgHex")
                if (!newBg.isNullOrBlank()) {
                    bgHex = newBg
                    applyNativeBackground(bgHex)
                }
                val pad = if (fullscreen) "14px" else "10px"
                val merged = VisualDocumentBuilder.buildThemeCssBody(css, pad, bgHex, fullscreen)
                    .replace("\\", "\\\\")
                    .replace("'", "\\'")
                    .replace("\n", "\\n")
                    .replace("\r", "")
                webView.evaluateJavascript(
                    "(function(){var el=document.getElementById('mobilehub-orca-theme');if(el){el.textContent='$merged';}})();",
                    null
                )
                result.success(true)
            }
            "setLayoutMode" -> {
                val mode = VisualDocumentBuilder.sanitizeLayoutMode(call.argument<String>("mode"))
                webView.evaluateJavascript(
                    "(function(){if(window.__mobilehubSetLayoutMode){window.__mobilehubSetLayoutMode('$mode');}})();",
                    null
                )
                result.success(true)
            }
            else -> result.notImplemented()
        }
    }

    override fun getView(): View = webView

    override fun dispose() {
        disposed = true
        channel.setMethodCallHandler(null)
        try {
            webView.stopLoading()
            webView.removeJavascriptInterface("OrcaVisualBridge")
            webView.loadUrl("about:blank")
            webView.destroy()
        } catch (_: Throwable) {}
    }
}
