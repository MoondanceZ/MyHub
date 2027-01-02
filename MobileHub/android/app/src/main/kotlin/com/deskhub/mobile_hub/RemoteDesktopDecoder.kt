package com.deskhub.mobile_hub

import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaCodecList
import android.media.MediaFormat
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.os.Looper
import android.os.Process
import android.util.Log
import android.view.Surface
import io.flutter.view.TextureRegistry
import java.io.ByteArrayOutputStream
import java.nio.ByteBuffer
import java.util.ArrayDeque
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit

/**
 * Low-latency asynchronous hardware H.264 / H.265 (HEVC) decoder rendering zero-copy into a
 * Flutter [TextureRegistry.SurfaceProducer] (Vulkan Impeller HardwareBuffer safe).
 *
 * Key guarantees against black screens:
 * - Uses [MediaCodec.Callback] asynchronous mode on a dedicated [HandlerThread] so even a single
 *   keyframe on a 0fps static desktop renders the instant hardware finishes decoding.
 * - Uses [TextureRegistry.SurfaceProducer] with lifecycle callbacks so background/resume/trim
 *   never leaves Impeller sampling an invalidated SurfaceTexture.
 * - Prefers hardware low-latency decoders (e.g. c2.qti.hevc.decoder.low_latency) with generous
 *   [MediaFormat.KEY_MAX_INPUT_SIZE] for 2K/4K desktop IDR frames.
 * - Reports render, surface-recovery, and decoder-error events back to Dart for automatic recovery.
 */
class RemoteDesktopDecoder(
    private val textureRegistry: TextureRegistry,
    private val onEvent: (String, Map<String, Any?>) -> Unit = { _, _ -> }
) {
    companion object {
        private const val TAG = "RemoteDesktopDecoder"
        const val CODEC_H264 = 1
        const val CODEC_HEVC = 5
        private const val MAX_PENDING_JOBS = 8
        private const val CONFIG_SCAN_LIMIT_BYTES = 4096
    }

    private data class DecoderCandidate(
        val name: String,
        val supportsLowLatencyFeature: Boolean
    )

    private data class FrameJob(
        val data: ByteArray,
        val codecType: Int,
        val width: Int,
        val height: Int,
        val ptsUs: Long,
        val isKeyFrame: Boolean
    )

    private val mainHandler = Handler(Looper.getMainLooper())

    private var surfaceProducer: TextureRegistry.SurfaceProducer? = null
    private var thread: HandlerThread? = null
    private var handler: Handler? = null

    // State accessed exclusively on the decoder HandlerThread (except during synchronized create/dispose)
    private var codec: MediaCodec? = null
    private var codecGeneration = 0
    private var configuredCodecType = 0
    private var configuredWidth = 0
    private var configuredHeight = 0
    private var awaitingKeyFrame = true
    private var surfaceReady = false
    private var renderedInEpoch = false
    private val availableInputs = ArrayDeque<Int>()
    private val pendingJobs = ArrayDeque<FrameJob>()

    @Volatile
    private var disposed = true

    fun supportsHevc(): Boolean {
        return try {
            val list = MediaCodecList(MediaCodecList.REGULAR_CODECS)
            list.codecInfos.any { info ->
                !info.isEncoder &&
                    info.supportedTypes.any { it.equals(MediaFormat.MIMETYPE_VIDEO_HEVC, ignoreCase = true) }
            }
        } catch (_: Exception) {
            false
        }
    }

    @Synchronized
    fun create(width: Int, height: Int): Long {
        dispose()
        disposed = false
        val w = width.coerceAtLeast(160)
        val h = height.coerceAtLeast(90)

        val producer = textureRegistry.createSurfaceProducer()
        producer.setSize(w, h)
        surfaceProducer = producer
        surfaceReady = true

        val t = HandlerThread("DesktopVideoDecoder", Process.THREAD_PRIORITY_URGENT_DISPLAY)
        t.start()
        thread = t
        val hdl = Handler(t.looper)
        handler = hdl

        hdl.post {
            configuredCodecType = 0
            configuredWidth = 0
            configuredHeight = 0
            awaitingKeyFrame = true
            renderedInEpoch = false
            availableInputs.clear()
            pendingJobs.clear()
        }

        producer.setCallback(object : TextureRegistry.SurfaceProducer.Callback {
            override fun onSurfaceAvailable() {
                if (disposed) return
                handler?.post {
                    if (disposed) return@post
                    surfaceReady = true
                    releaseCodecOnly()
                    awaitingKeyFrame = true
                    renderedInEpoch = false
                    emitEvent("onSurfaceAvailable", emptyMap())
                }
            }

            override fun onSurfaceCleanup() {
                val activeHandler = handler ?: return
                if (Looper.myLooper() == activeHandler.looper) {
                    surfaceReady = false
                    releaseCodecOnly()
                    pendingJobs.clear()
                    awaitingKeyFrame = true
                    renderedInEpoch = false
                    return
                }
                // Synchronously detach MediaCodec from the Surface before Impeller destroys it.
                val done = CountDownLatch(1)
                val posted = activeHandler.post {
                    try {
                        surfaceReady = false
                        releaseCodecOnly()
                        pendingJobs.clear()
                        awaitingKeyFrame = true
                        renderedInEpoch = false
                    } finally {
                        done.countDown()
                    }
                }
                if (posted) {
                    try {
                        done.await(300, TimeUnit.MILLISECONDS)
                    } catch (_: Exception) {
                    }
                }
            }

            override fun onSurfaceDestroyed() {
                onSurfaceCleanup()
            }
        })

        return producer.id()
    }

    fun feed(
        data: ByteArray,
        width: Int,
        height: Int,
        ptsUs: Long,
        isKeyFrame: Boolean,
        codecType: Int = CODEC_H264
    ): Boolean {
        if (disposed || data.isEmpty()) return false
        val hdl = handler ?: return false
        val job = FrameJob(data, codecType, width.coerceAtLeast(160), height.coerceAtLeast(90), ptsUs, isKeyFrame)
        hdl.post {
            if (disposed) return@post
            enqueueJob(job)
            pumpInputs()
        }
        return true
    }

    fun reset() {
        handler?.post {
            if (disposed) return@post
            pendingJobs.clear()
            releaseCodecOnly()
            awaitingKeyFrame = true
            renderedInEpoch = false
        }
    }

    @Synchronized
    fun dispose() {
        disposed = true
        val hdl = handler
        val t = thread
        handler = null
        thread = null
        val producer = surfaceProducer
        surfaceProducer = null
        try {
            producer?.setCallback(null)
        } catch (_: Exception) {
        }

        if (hdl != null && t != null && t.isAlive) {
            val done = CountDownLatch(1)
            hdl.post {
                surfaceReady = false
                pendingJobs.clear()
                releaseCodecOnly()
                done.countDown()
            }
            try {
                done.await(500, TimeUnit.MILLISECONDS)
            } catch (_: Exception) {
            }
            try {
                t.quitSafely()
            } catch (_: Exception) {
            }
        } else {
            releaseCodecOnly()
        }

        try {
            producer?.release()
        } catch (_: Exception) {
        }
    }

    private fun enqueueJob(job: FrameJob) {
        if (job.isKeyFrame) {
            // A fresh IDR supersedes all older queued frames for lowest possible latency.
            pendingJobs.clear()
            pendingJobs.addLast(job)
            return
        }
        // If we are waiting for an IDR and no IDR is already queued ahead of this delta, drop it.
        if (awaitingKeyFrame && pendingJobs.isEmpty()) {
            return
        }
        if (pendingJobs.size >= MAX_PENDING_JOBS) {
            // Never drop an intermediate P-frame while continuing to decode subsequent deltas that
            // reference it: flush the backlog, gate on the next IDR, and request a fresh keyframe.
            Log.w(TAG, "Decoder input backlog >= $MAX_PENDING_JOBS, flushing and requesting IDR")
            pendingJobs.clear()
            awaitingKeyFrame = true
            emitEvent(
                "onKeyFrameNeeded",
                mapOf(
                    "codec" to codecLabel(job.codecType),
                    "reason" to "queue_overflow"
                )
            )
            return
        }
        pendingJobs.addLast(job)
    }

    private fun pumpInputs() {
        if (disposed || !surfaceReady) return
        while (pendingJobs.isNotEmpty() && !disposed && surfaceReady) {
            val job = pendingJobs.peekFirst() ?: break
            val needReconfig = codec == null ||
                job.width != configuredWidth ||
                job.height != configuredHeight ||
                job.codecType != configuredCodecType

            if (needReconfig) {
                if (!job.isKeyFrame && !containsConfig(job.data, job.codecType)) {
                    pendingJobs.pollFirst()
                    continue
                }
                if (!initCodec(job.codecType, job.width, job.height, job.data)) {
                    pendingJobs.clear()
                    awaitingKeyFrame = true
                    emitEvent(
                        "onDecoderError",
                        mapOf(
                            "codec" to codecLabel(job.codecType),
                            "reason" to "init_failed"
                        )
                    )
                    return
                }
                // Keep this IDR at the head of pendingJobs; MediaCodec async callback will deliver
                // the first input buffer within <1ms and immediately call pumpInputs() again.
                return
            }

            if (awaitingKeyFrame && !job.isKeyFrame) {
                pendingJobs.pollFirst()
                continue
            }

            if (availableInputs.isEmpty()) {
                return
            }

            val mc = codec ?: return
            val inIdx = availableInputs.pollFirst() ?: return
            pendingJobs.pollFirst()

            try {
                val inBuf = mc.getInputBuffer(inIdx)
                if (inBuf == null) {
                    mc.queueInputBuffer(inIdx, 0, 0, job.ptsUs, 0)
                    continue
                }
                inBuf.clear()
                if (inBuf.capacity() < job.data.size) {
                    Log.w(TAG, "Input buffer ${inBuf.capacity()}B < frame ${job.data.size}B, forcing reconfig")
                    mc.queueInputBuffer(inIdx, 0, 0, job.ptsUs, 0)
                    releaseCodecOnly()
                    awaitingKeyFrame = true
                    emitEvent("onDecoderError", mapOf("codec" to codecLabel(job.codecType), "reason" to "buffer_too_small"))
                    return
                }
                inBuf.put(job.data)
                val flags = if (job.isKeyFrame) MediaCodec.BUFFER_FLAG_KEY_FRAME else 0
                mc.queueInputBuffer(inIdx, 0, job.data.size, job.ptsUs, flags)
                if (job.isKeyFrame) awaitingKeyFrame = false
            } catch (e: Exception) {
                Log.w(TAG, "queueInputBuffer failed: ${e.message}")
                releaseCodecOnly()
                awaitingKeyFrame = true
                emitEvent(
                    "onDecoderError",
                    mapOf("codec" to codecLabel(job.codecType), "reason" to (e.message ?: "queue_error"))
                )
                return
            }
        }
    }

    private fun acquireSurfaceForSize(width: Int, height: Int, forceNew: Boolean = false): Surface? {
        val producer = surfaceProducer ?: return null
        if (producer.width != width || producer.height != height) {
            producer.setSize(width, height)
        }
        return try {
            if (forceNew) producer.forcedNewSurface else producer.surface
        } catch (e: Exception) {
            Log.w(TAG, "Failed to get SurfaceProducer surface: ${e.message}")
            null
        }
    }

    private fun initCodec(codecType: Int, width: Int, height: Int, annexB: ByteArray): Boolean {
        val hadCodec = codec != null || configuredCodecType != 0
        releaseCodecOnly()
        val hdl = handler ?: return false
        val outSurface = acquireSurfaceForSize(width, height, forceNew = hadCodec) ?: return false
        val isHevc = codecType == CODEC_HEVC
        val mime = if (isHevc) MediaFormat.MIMETYPE_VIDEO_HEVC else MediaFormat.MIMETYPE_VIDEO_AVC

        val candidates = selectDecoderCandidates(mime)
        for (candidate in candidates) {
            if (tryStartCodec(candidate.name, candidate.supportsLowLatencyFeature, mime, isHevc, codecType, width, height, annexB, outSurface, hdl, useLowLatencyHints = true)) {
                return true
            }
            // Retry the same hardware decoder with clean standard keys before abandoning it.
            if (tryStartCodec(candidate.name, false, mime, isHevc, codecType, width, height, annexB, outSurface, hdl, useLowLatencyHints = false)) {
                return true
            }
        }
        // Final fallback via platform default MIME lookup
        return tryStartCodec(null, false, mime, isHevc, codecType, width, height, annexB, outSurface, hdl, useLowLatencyHints = false)
    }

    private fun tryStartCodec(
        decoderName: String?,
        supportsLowLatencyFeature: Boolean,
        mime: String,
        isHevc: Boolean,
        codecType: Int,
        width: Int,
        height: Int,
        annexB: ByteArray,
        outSurface: Surface,
        hdl: Handler,
        useLowLatencyHints: Boolean
    ): Boolean {
        var mc: MediaCodec? = null
        return try {
            val format = MediaFormat.createVideoFormat(mime, width, height)
            // Right-sized input buffer headroom for crisp 1080p/2K/4K desktop IDR frames without
            // over-allocating DMA-BUF rings on mobile SoCs.
            val maxInputBytes = maxOf((width * height) / 2, 1536 * 1024)
            format.setInteger(MediaFormat.KEY_MAX_INPUT_SIZE, maxInputBytes)
            if (isHevc) {
                val csd = extractHevcCsd(annexB)
                if (csd != null) format.setByteBuffer("csd-0", ByteBuffer.wrap(csd))
            } else {
                val (sps, pps) = extractSpsPps(annexB)
                if (sps != null) format.setByteBuffer("csd-0", ByteBuffer.wrap(sps))
                if (pps != null) format.setByteBuffer("csd-1", ByteBuffer.wrap(pps))
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) {
                format.setInteger(MediaFormat.KEY_PRIORITY, 0)
            }
            if (useLowLatencyHints) {
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R && supportsLowLatencyFeature) {
                    format.setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
                }
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) {
                    format.setInteger(MediaFormat.KEY_OPERATING_RATE, 120)
                }
                try {
                    format.setInteger("vendor.low-latency.enable", 1)
                } catch (_: Exception) {
                }
                if (decoderName != null && decoderName.contains("qti", ignoreCase = true)) {
                    try {
                        format.setInteger("vendor.qti-ext-dec-low-latency.enable", 1)
                        format.setInteger("vendor.qti-ext-dec-picture-order.enable", 1)
                    } catch (_: Exception) {
                    }
                } else if (decoderName != null && decoderName.contains("hisi", ignoreCase = true)) {
                    try {
                        format.setInteger("vendor.hisi-ext-low-latency-video-dec.video-scene-for-low-latency-req", 1)
                    } catch (_: Exception) {
                    }
                }
            }

            mc = if (decoderName != null) {
                MediaCodec.createByCodecName(decoderName)
            } else {
                MediaCodec.createDecoderByType(mime)
            }

            val gen = ++codecGeneration
            mc.setCallback(object : MediaCodec.Callback() {
                override fun onInputBufferAvailable(c: MediaCodec, index: Int) {
                    if (disposed || gen != codecGeneration || c !== codec) return
                    availableInputs.addLast(index)
                    pumpInputs()
                }

                override fun onOutputBufferAvailable(c: MediaCodec, index: Int, info: MediaCodec.BufferInfo) {
                    if (disposed || gen != codecGeneration || c !== codec) return
                    try {
                        // During short catch-up bursts (pendingJobs >= 2), skip presenting stale
                        // intermediate outputs while preserving DPB decode continuity.
                        val shouldRender = info.size > 0 && pendingJobs.size < 2
                        c.releaseOutputBuffer(index, shouldRender)
                        if (shouldRender && !renderedInEpoch) {
                            renderedInEpoch = true
                            emitEvent(
                                "onFrameRendered",
                                mapOf(
                                    "codec" to codecLabel(configuredCodecType),
                                    "width" to configuredWidth,
                                    "height" to configuredHeight
                                )
                            )
                        }
                    } catch (e: Exception) {
                        Log.w(TAG, "releaseOutputBuffer failed: ${e.message}")
                        releaseCodecOnly()
                        awaitingKeyFrame = true
                        emitEvent(
                            "onDecoderError",
                            mapOf("codec" to codecLabel(codecType), "reason" to (e.message ?: "render_error"))
                        )
                    }
                }

                override fun onError(c: MediaCodec, e: MediaCodec.CodecException) {
                    if (disposed || gen != codecGeneration || c !== codec) return
                    Log.w(TAG, "MediaCodec async error (${decoderName ?: mime}): ${e.diagnosticInfo}")
                    releaseCodecOnly()
                    awaitingKeyFrame = true
                    emitEvent(
                        "onDecoderError",
                        mapOf("codec" to codecLabel(codecType), "reason" to e.diagnosticInfo)
                    )
                }

                override fun onOutputFormatChanged(c: MediaCodec, format: MediaFormat) {
                    // Never call surfaceProducer.setSize() here: SurfaceProducer already matches
                    // configuredWidth x configuredHeight and replacing its ImageReader mid-stream
                    // disconnects MediaCodec's active Surface!
                    Log.i(TAG, "Output format changed (${decoderName ?: mime}): $format")
                }
            }, hdl)

            mc.configure(format, outSurface, null, 0)
            mc.start()

            codec = mc
            configuredCodecType = codecType
            configuredWidth = width
            configuredHeight = height
            awaitingKeyFrame = true
            renderedInEpoch = false
            availableInputs.clear()
            Log.i(TAG, "Started async decoder ${decoderName ?: mime} (ll=$useLowLatencyHints) ${width}x$height (gen=$gen)")
            true
        } catch (e: Exception) {
            Log.w(TAG, "Failed to start decoder ${decoderName ?: mime} (ll=$useLowLatencyHints): ${e.message}")
            try {
                mc?.release()
            } catch (_: Exception) {
            }
            false
        }
    }

    private fun selectDecoderCandidates(mime: String): List<DecoderCandidate> {
        val lowLatencyHw = ArrayList<DecoderCandidate>()
        val regularHw = ArrayList<DecoderCandidate>()
        try {
            val list = MediaCodecList(MediaCodecList.REGULAR_CODECS)
            for (info in list.codecInfos) {
                if (info.isEncoder) continue
                if (!info.supportedTypes.any { it.equals(mime, ignoreCase = true) }) continue
                val name = info.name
                if (name.contains(".secure", ignoreCase = true)) continue
                val isSw = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                    info.isSoftwareOnly
                } else {
                    name.startsWith("OMX.google.", ignoreCase = true) ||
                        name.startsWith("c2.android.", ignoreCase = true)
                }
                if (isSw) continue
                var supportsLlFeature = false
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                    try {
                        val caps = info.getCapabilitiesForType(mime)
                        supportsLlFeature = caps.isFeatureSupported(MediaCodecInfo.CodecCapabilities.FEATURE_LowLatency)
                    } catch (_: Exception) {
                    }
                }
                val isLowLatency = supportsLlFeature || name.contains("low_latency", ignoreCase = true)
                val candidate = DecoderCandidate(name, supportsLlFeature)
                if (isLowLatency) {
                    lowLatencyHw.add(candidate)
                } else {
                    regularHw.add(candidate)
                }
            }
        } catch (_: Exception) {
        }
        return lowLatencyHw + regularHw
    }

    private fun releaseCodecOnly() {
        codecGeneration++
        availableInputs.clear()
        val mc = codec
        codec = null
        configuredCodecType = 0
        configuredWidth = 0
        configuredHeight = 0
        if (mc != null) {
            try {
                mc.stop()
            } catch (_: Exception) {
            }
            try {
                mc.release()
            } catch (_: Exception) {
            }
        }
    }

    private fun emitEvent(method: String, args: Map<String, Any?>) {
        if (disposed) return
        mainHandler.post {
            if (!disposed) {
                try {
                    onEvent(method, args)
                } catch (_: Exception) {
                }
            }
        }
    }

    private fun codecLabel(codecType: Int): String =
        if (codecType == CODEC_HEVC) "hevc" else "h264"

    private fun containsConfig(data: ByteArray, codecType: Int): Boolean {
        return if (codecType == CODEC_HEVC) {
            extractHevcCsd(data) != null
        } else {
            extractSpsPps(data).first != null
        }
    }

    private fun findAnnexBStarts(data: ByteArray, limitBytes: Int = CONFIG_SCAN_LIMIT_BYTES): List<Pair<Int, Int>> {
        val starts = ArrayList<Pair<Int, Int>>()
        val scanEnd = minOf(data.size, limitBytes)
        var i = 0
        while (i + 3 < scanEnd) {
            if (data[i].toInt() == 0 && data[i + 1].toInt() == 0) {
                if (data[i + 2].toInt() == 1) {
                    starts.add(i to 3)
                    i += 3
                    continue
                } else if (i + 3 < scanEnd && data[i + 2].toInt() == 0 && data[i + 3].toInt() == 1) {
                    starts.add(i to 4)
                    i += 4
                    continue
                }
            }
            i++
        }
        return starts
    }

    private fun extractHevcCsd(data: ByteArray): ByteArray? {
        val starts = findAnnexBStarts(data)
        var vps: ByteArray? = null
        var sps: ByteArray? = null
        var pps: ByteArray? = null
        for (idx in starts.indices) {
            val (pos, scLen) = starts[idx]
            val nalStart = pos + scLen
            val end = if (idx + 1 < starts.size) starts[idx + 1].first else data.size
            if (nalStart + 1 >= end) continue
            val nalType = (data[nalStart].toInt() shr 1) and 0x3F
            if (nalType == 32 && vps == null) {
                vps = data.copyOfRange(pos, end)
            } else if (nalType == 33 && sps == null) {
                sps = data.copyOfRange(pos, end)
            } else if (nalType == 34 && pps == null) {
                pps = data.copyOfRange(pos, end)
            } else if (nalType <= 21) {
                break // Reached first VCL slice
            }
            if (vps != null && sps != null && pps != null) break
        }
        if (vps == null && sps == null) return null
        val out = ByteArrayOutputStream()
        if (vps != null) out.write(vps)
        if (sps != null) out.write(sps)
        if (pps != null) out.write(pps)
        return out.toByteArray()
    }

    private fun extractSpsPps(data: ByteArray): Pair<ByteArray?, ByteArray?> {
        var sps: ByteArray? = null
        var pps: ByteArray? = null
        val starts = findAnnexBStarts(data)
        for (idx in starts.indices) {
            val (pos, scLen) = starts[idx]
            val nalStart = pos + scLen
            val end = if (idx + 1 < starts.size) starts[idx + 1].first else data.size
            if (nalStart >= end) continue
            val nalType = data[nalStart].toInt() and 0x1F
            if (nalType == 7 && sps == null) {
                sps = data.copyOfRange(pos, end)
            } else if (nalType == 8 && pps == null) {
                pps = data.copyOfRange(pos, end)
            } else if (nalType == 1 || nalType == 5) {
                break // Reached first VCL slice
            }
            if (sps != null && pps != null) break
        }
        return sps to pps
    }
}
