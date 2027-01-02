package com.deskhub.mobile_hub

import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioTrack
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.os.Process
import java.util.ArrayDeque

/**
 * Low-latency stereo IMA-ADPCM remote desktop audio player backed by Android AudioTrack.
 * Matches DeskHub's DesktopAudio.cpp 48kHz stereo 20ms (960-sample, 967-byte) wire format.
 */
class RemoteDesktopAudioPlayer {
    companion object {
        private const val ADPCM_HEADER_BYTES = 8
        private const val MAX_QUEUED_FRAMES = 8 // <= 160ms latency ceiling

        private val IMA_INDEX_TABLE = intArrayOf(
            -1, -1, -1, -1, 2, 4, 6, 8,
            -1, -1, -1, -1, 2, 4, 6, 8
        )

        private val IMA_STEP_TABLE = intArrayOf(
            7, 8, 9, 10, 11, 12, 13, 14, 16, 17,
            19, 21, 23, 25, 28, 31, 34, 37, 41, 45,
            50, 55, 60, 66, 73, 80, 88, 97, 107, 118,
            130, 143, 157, 173, 190, 209, 230, 253, 279, 307,
            337, 371, 408, 449, 494, 544, 598, 658, 724, 796,
            876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066,
            2272, 2499, 2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358,
            5894, 6484, 7132, 7845, 8630, 9493, 10442, 11487, 12635, 13899,
            15289, 16818, 18500, 20350, 22385, 24623, 27086, 29794, 32767
        )

        fun decodeStereoAdpcm(data: ByteArray): ShortArray? {
            if (data.size < ADPCM_HEADER_BYTES) return null
            val totalSamples = 1 + (data.size - ADPCM_HEADER_BYTES)
            if (totalSamples <= 0 || totalSamples > 4096) return null
            val out = ShortArray(totalSamples * 2)
            val written = decodeStereoAdpcmInto(data, out)
            return if (written > 0) out else null
        }

        fun decodeStereoAdpcmInto(data: ByteArray, out: ShortArray): Int {
            if (data.size < ADPCM_HEADER_BYTES) return 0
            val totalSamples = 1 + (data.size - ADPCM_HEADER_BYTES)
            val neededShorts = totalSamples * 2
            if (totalSamples <= 0 || totalSamples > 4096 || out.size < neededShorts) return 0

            var predL = (((data[0].toInt() and 0xFF) or ((data[1].toInt() and 0xFF) shl 8)).toShort()).toInt()
            var idxL = (data[2].toInt() and 0xFF).coerceIn(0, 88)
            var predR = (((data[4].toInt() and 0xFF) or ((data[5].toInt() and 0xFF) shl 8)).toShort()).toInt()
            var idxR = (data[6].toInt() and 0xFF).coerceIn(0, 88)

            out[0] = predL.toShort()
            out[1] = predR.toShort()

            for (i in 1 until totalSamples) {
                val packed = data[ADPCM_HEADER_BYTES + i - 1].toInt() and 0xFF
                val nL = packed and 0x0F
                val nR = (packed ushr 4) and 0x0F

                val stepL = IMA_STEP_TABLE[idxL]
                var diffL = stepL ushr 3
                if ((nL and 4) != 0) diffL += stepL
                if ((nL and 2) != 0) diffL += stepL ushr 1
                if ((nL and 1) != 0) diffL += stepL ushr 2
                predL = (if ((nL and 8) != 0) predL - diffL else predL + diffL).coerceIn(-32768, 32767)
                idxL = (idxL + IMA_INDEX_TABLE[nL]).coerceIn(0, 88)
                out[i * 2] = predL.toShort()

                val stepR = IMA_STEP_TABLE[idxR]
                var diffR = stepR ushr 3
                if ((nR and 4) != 0) diffR += stepR
                if ((nR and 2) != 0) diffR += stepR ushr 1
                if ((nR and 1) != 0) diffR += stepR ushr 2
                predR = (if ((nR and 8) != 0) predR - diffR else predR + diffR).coerceIn(-32768, 32767)
                idxR = (idxR + IMA_INDEX_TABLE[nR]).coerceIn(0, 88)
                out[i * 2 + 1] = predR.toShort()
            }
            return neededShorts
        }
    }

    private data class AudioChunk(
        val data: ByteArray,
        val sampleRate: Int,
        val channels: Int
    )

    private val queueLock = Any()
    private val queue = ArrayDeque<AudioChunk>()
    private var drainScheduled = false
    @Volatile
    private var disposed = false

    private var workerThread: HandlerThread? = null
    private var workerHandler: Handler? = null
    private var audioTrack: AudioTrack? = null
    private var openRate = 0
    private var openChannels = 0
    // Preallocated scratch buffer on the worker thread (eliminates 50Hz ShortArray(1920) GC churn)
    private var pcmScratch = ShortArray(1920)

    private val drainRunnable = Runnable { drainQueue() }

    private fun ensureWorker(): Handler? {
        synchronized(queueLock) {
            if (disposed) return null
            var h = workerHandler
            if (h == null) {
                val t = HandlerThread("DesktopAudioPlayer", Process.THREAD_PRIORITY_AUDIO)
                t.start()
                workerThread = t
                h = Handler(t.looper)
                workerHandler = h
            }
            return h
        }
    }

    fun feed(data: ByteArray, sampleRate: Int, channels: Int): Boolean {
        if (disposed || data.size < ADPCM_HEADER_BYTES || channels != 2) return false
        val rate = if (sampleRate in 8000..96000) sampleRate else 48000
        val handler = ensureWorker() ?: return false
        var shouldPost = false
        synchronized(queueLock) {
            if (disposed) return false
            while (queue.size >= MAX_QUEUED_FRAMES) {
                queue.removeFirst()
            }
            queue.addLast(AudioChunk(data, rate, channels))
            if (!drainScheduled) {
                drainScheduled = true
                shouldPost = true
            }
        }
        if (shouldPost) {
            handler.post(drainRunnable)
        }
        return true
    }

    fun reset() {
        val handler: Handler?
        synchronized(queueLock) {
            queue.clear()
            handler = workerHandler
        }
        handler?.post { releaseTrackOnWorker() }
    }

    fun dispose() {
        val handler: Handler?
        val thread: HandlerThread?
        synchronized(queueLock) {
            disposed = true
            queue.clear()
            handler = workerHandler
            thread = workerThread
            workerHandler = null
            workerThread = null
            drainScheduled = false
        }
        if (handler != null) {
            handler.post {
                releaseTrackOnWorker()
                thread?.quitSafely()
            }
        } else {
            thread?.quitSafely()
        }
    }

    private fun drainQueue() {
        while (true) {
            val chunk: AudioChunk?
            synchronized(queueLock) {
                if (disposed || queue.isEmpty()) {
                    drainScheduled = false
                    return
                }
                chunk = queue.removeFirst()
            }
            if (chunk != null) {
                playChunkOnWorker(chunk)
            }
        }
    }

    private fun playChunkOnWorker(chunk: AudioChunk) {
        val totalSamples = 1 + (chunk.data.size - ADPCM_HEADER_BYTES)
        val neededShorts = totalSamples * 2
        if (totalSamples <= 0 || totalSamples > 4096) return
        if (pcmScratch.size < neededShorts) {
            pcmScratch = ShortArray(neededShorts)
        }
        val decodedShorts = decodeStereoAdpcmInto(chunk.data, pcmScratch)
        if (decodedShorts <= 0) return
        val track = ensureTrackOnWorker(chunk.sampleRate, chunk.channels) ?: return
        try {
            val written = track.write(pcmScratch, 0, decodedShorts)
            if (written < 0) {
                releaseTrackOnWorker()
            }
        } catch (_: Throwable) {
            releaseTrackOnWorker()
        }
    }

    private fun ensureTrackOnWorker(sampleRate: Int, channels: Int): AudioTrack? {
        val cur = audioTrack
        if (cur != null && cur.state == AudioTrack.STATE_INITIALIZED &&
            openRate == sampleRate && openChannels == channels
        ) {
            if (cur.playState != AudioTrack.PLAYSTATE_PLAYING) {
                try {
                    cur.play()
                } catch (_: Throwable) {
                    releaseTrackOnWorker()
                    return null
                }
            }
            return cur
        }

        releaseTrackOnWorker()
        val channelMask = if (channels == 1) {
            AudioFormat.CHANNEL_OUT_MONO
        } else {
            AudioFormat.CHANNEL_OUT_STEREO
        }
        val minBuf = AudioTrack.getMinBufferSize(
            sampleRate,
            channelMask,
            AudioFormat.ENCODING_PCM_16BIT
        )
        if (minBuf <= 0) return null
        val frameBytes20ms = (sampleRate / 50) * channels * 2
        val bufferBytes = maxOf(minBuf, frameBytes20ms * 4)

        val attrs = AudioAttributes.Builder()
            .setUsage(AudioAttributes.USAGE_MEDIA)
            .setContentType(AudioAttributes.CONTENT_TYPE_UNKNOWN)
            .build()
        val format = AudioFormat.Builder()
            .setSampleRate(sampleRate)
            .setChannelMask(channelMask)
            .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
            .build()

        return try {
            val builder = AudioTrack.Builder()
                .setAudioAttributes(attrs)
                .setAudioFormat(format)
                .setBufferSizeInBytes(bufferBytes)
                .setTransferMode(AudioTrack.MODE_STREAM)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                builder.setPerformanceMode(AudioTrack.PERFORMANCE_MODE_LOW_LATENCY)
            }
            val track = builder.build()
            if (track.state != AudioTrack.STATE_INITIALIZED) {
                track.release()
                null
            } else {
                track.play()
                audioTrack = track
                openRate = sampleRate
                openChannels = channels
                track
            }
        } catch (_: Throwable) {
            null
        }
    }

    private fun releaseTrackOnWorker() {
        val track = audioTrack
        audioTrack = null
        openRate = 0
        openChannels = 0
        if (track != null) {
            try {
                if (track.playState == AudioTrack.PLAYSTATE_PLAYING) {
                    track.pause()
                }
                track.flush()
                track.stop()
            } catch (_: Throwable) {}
            try {
                track.release()
            } catch (_: Throwable) {}
        }
    }
}
