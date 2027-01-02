import 'dart:typed_data';

/// Transport mode for remote desktop sessions.
/// V1 implements [lanWs]; [wanRelay] and [wanDirect] are reserved for Phase 2 internet access.
enum DesktopTransportMode {
  lanWs,
  wanRelay,
  wanDirect,
}

class DesktopEndpoint {
  const DesktopEndpoint({
    required this.mode,
    required this.uri,
    required this.token,
    required this.hostId,
    required this.hostName,
    this.deviceId = '',
    this.deviceName = 'MobileHub',
    this.relayRoomId,
    this.relayUrl = '',
    this.relayToken = '',
    this.relayUdpPort = 8096,
    this.preferWanOnly = false,
  });

  final DesktopTransportMode mode;
  final Uri uri;
  final String token;
  final String hostId;
  final String hostName;
  final String deviceId;
  final String deviceName;
  final String? relayRoomId;
  final String relayUrl;
  final String relayToken;
  final int relayUdpPort;
  final bool preferWanOnly;

  bool get hasLan => uri.host.isNotEmpty && !preferWanOnly;
  bool get hasWan => relayUrl.trim().isNotEmpty && relayToken.trim().isNotEmpty;
  bool get isWan => mode != DesktopTransportMode.lanWs;
}

class RemoteMonitorInfo {
  const RemoteMonitorInfo({
    required this.index,
    required this.name,
    required this.friendlyName,
    required this.deviceName,
    required this.left,
    required this.top,
    required this.width,
    required this.height,
    required this.refreshHz,
    required this.isPrimary,
  });

  final int index;
  final String name;
  final String friendlyName;
  final String deviceName;
  final int left;
  final int top;
  final int width;
  final int height;
  final int refreshHz;
  final bool isPrimary;

  String get shortTag {
    final res = width >= 3800
        ? '4K'
        : width >= 2500
            ? '2K'
            : height >= 1080
                ? '1080p'
                : '${height}p';
    return '屏 ${index + 1} · $res';
  }

  String get resolutionLabel => '$width × $height · ${refreshHz}Hz';

  factory RemoteMonitorInfo.fromJson(Map<String, dynamic> m) => RemoteMonitorInfo(
        index: (m['index'] as num?)?.toInt() ?? 0,
        name: (m['name'] ?? '显示器').toString(),
        friendlyName: (m['friendlyName'] ?? '').toString(),
        deviceName: (m['deviceName'] ?? '').toString(),
        left: (m['left'] as num?)?.toInt() ?? 0,
        top: (m['top'] as num?)?.toInt() ?? 0,
        width: (m['width'] as num?)?.toInt() ?? 1920,
        height: (m['height'] as num?)?.toInt() ?? 1080,
        refreshHz: (m['refreshHz'] as num?)?.toInt() ?? 60,
        isPrimary: m['isPrimary'] == true,
      );
}

enum DesktopQualityPreset {
  smooth('smooth', '流畅', '720p', 1280, 720, 3000, '~3 Mbps'),
  balanced('balanced', '均衡', '1080p', 1920, 1080, 8000, '~8 Mbps'),
  ultraEco('ultra_eco', '2K省流', '2K·10M', 2560, 1440, 10000, '~10 Mbps'),
  ultra('ultra', '超清', '2K·16M', 2560, 1440, 16000, '~16 Mbps'),
  original('original', '原画', '4K极清', 3840, 2160, 26000, '~26 Mbps');

  const DesktopQualityPreset(
    this.id,
    this.label,
    this.subLabel,
    this.maxWidth,
    this.maxHeight,
    this.bitrateKbps,
    this.bandwidthLabel,
  );

  final String id;
  final String label;
  final String subLabel;
  final int maxWidth;
  final int maxHeight;
  final int bitrateKbps;
  final String bandwidthLabel;

  static DesktopQualityPreset fromId(String? id) {
    for (final p in values) {
      if (p.id == id) return p;
    }
    return DesktopQualityPreset.ultra;
  }
}

enum DesktopTouchMode { virtualMouse, direct, trackpad }

enum StickyModState { off, once, locked }

class DesktopMacroEntry {
  const DesktopMacroEntry({
    required this.combo,
    required this.label,
    this.custom = false,
  });

  final String combo;
  final String label;
  final bool custom;

  Map<String, dynamic> toJson() => {
        'combo': combo,
        'label': label,
        'custom': custom,
      };

  factory DesktopMacroEntry.fromJson(Map<String, dynamic> m) => DesktopMacroEntry(
        combo: (m['combo'] ?? '').toString(),
        label: (m['label'] ?? '').toString(),
        custom: m['custom'] == true,
      );
}

class DesktopStreamStats {
  const DesktopStreamStats({
    this.codec = 'h264',
    this.encoderName = '',
    this.width = 0,
    this.height = 0,
    this.targetFps = 60,
    this.measuredFps = 0,
    this.bitrateKbps = 5000,
    this.measuredKbps = 0,
    this.rttMs = 0,
    this.paused = false,
  });

  final String codec;
  final String encoderName;
  final int width;
  final int height;
  final int targetFps;
  final int measuredFps;
  final int bitrateKbps;
  final int measuredKbps;
  final int rttMs;
  final bool paused;

  String get shortResLabel {
    if (width <= 0 || height <= 0) return '连接中';
    if (width >= 3800) return '4K';
    if (width >= 2500) return '2K';
    if (height >= 1060) return '1080p';
    if (height >= 700) return '720p';
    return '${height}p';
  }

  DesktopStreamStats copyWith({
    String? codec,
    String? encoderName,
    int? width,
    int? height,
    int? targetFps,
    int? measuredFps,
    int? bitrateKbps,
    int? measuredKbps,
    int? rttMs,
    bool? paused,
  }) =>
      DesktopStreamStats(
        codec: codec ?? this.codec,
        encoderName: encoderName ?? this.encoderName,
        width: width ?? this.width,
        height: height ?? this.height,
        targetFps: targetFps ?? this.targetFps,
        measuredFps: measuredFps ?? this.measuredFps,
        bitrateKbps: bitrateKbps ?? this.bitrateKbps,
        measuredKbps: measuredKbps ?? this.measuredKbps,
        rttMs: rttMs ?? this.rttMs,
        paused: paused ?? this.paused,
      );
}

/// Versioned 20-byte Big-Endian binary packet matching DeskHub's RemoteDesktopFramePacket.
class DesktopFramePacket {
  const DesktopFramePacket({
    required this.version,
    required this.codec,
    required this.flags,
    required this.monitorIndex,
    required this.sequence,
    required this.timestampMs,
    required this.width,
    required this.height,
    required this.payload,
  });

  static const int protocolVersion = 1;
  static const int headerSize = 20;
  static const int codecH264 = 1;
  static const int codecJpeg = 2;
  static const int codecHevc = 5;
  static const int codecAudioAdpcm = 6;
  static const int flagKeyFrame = 1 << 0;
  static const int flagConfig = 1 << 1;
  static const int flagMonitorChanged = 1 << 2;

  final int version;
  final int codec;
  final int flags;
  final int monitorIndex;
  final int sequence;
  final int timestampMs;
  final int width;
  final int height;
  final Uint8List payload;

  bool get isH264 => codec == codecH264;
  bool get isHevc => codec == codecHevc;
  bool get isHardwareVideo => isH264 || isHevc;
  bool get isJpeg => codec == codecJpeg;
  bool get isAudio => codec == codecAudioAdpcm;
  bool get isKeyFrame => (flags & flagKeyFrame) != 0;
  bool get isConfig => (flags & flagConfig) != 0;

  static DesktopFramePacket? tryDecode(Uint8List raw) {
    if (raw.length < headerSize) return null;
    if (raw[0] != protocolVersion) return null;
    final bd = ByteData.sublistView(raw, 0, headerSize);
    final payloadLen = bd.getUint32(16, Endian.big);
    if (headerSize + payloadLen != raw.length) return null;
    return DesktopFramePacket(
      version: raw[0],
      codec: raw[1],
      flags: raw[2],
      monitorIndex: raw[3],
      sequence: bd.getUint32(4, Endian.big),
      timestampMs: bd.getUint32(8, Endian.big),
      width: bd.getUint16(12, Endian.big),
      height: bd.getUint16(14, Endian.big),
      payload: Uint8List.sublistView(raw, headerSize, raw.length),
    );
  }
}
