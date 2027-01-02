import 'dart:typed_data';

class ClipboardEntry {
  const ClipboardEntry({
    required this.source,
    required this.timestamp,
    this.text = '',
    this.imageBytes,
  });

  final String source; // 'pc' | 'phone'
  final int timestamp;
  final String text;
  final Uint8List? imageBytes;

  bool get isImage => imageBytes != null && imageBytes!.isNotEmpty;

  Map<String, dynamic> toJson() => {
        'source': source,
        'timestamp': timestamp,
        'text': text,
      };

  factory ClipboardEntry.fromJson(Map<String, dynamic> m) => ClipboardEntry(
        source: (m['source'] ?? 'pc').toString(),
        timestamp: (m['timestamp'] as num?)?.toInt() ?? 0,
        text: (m['text'] ?? '').toString(),
      );
}

class PairedHost {
  const PairedHost({
    required this.hostId,
    required this.name,
    required this.ip,
    this.port = 8765,
    required this.token,
    this.lastConnectedAt = 0,
    this.relayEnabled = false,
    this.relayUrl = '',
    this.relayToken = '',
    this.relayUdpPort = 8096,
  });

  final String hostId;
  final String name;
  final String ip;
  final int port;
  final String token;
  final int lastConnectedAt;
  final bool relayEnabled;
  final String relayUrl;
  final String relayToken;
  final int relayUdpPort;

  bool get hasWanRelay =>
      relayEnabled && relayUrl.trim().isNotEmpty && relayToken.trim().isNotEmpty;

  PairedHost copyWith({
    String? name,
    String? ip,
    int? port,
    String? token,
    int? lastConnectedAt,
    bool? relayEnabled,
    String? relayUrl,
    String? relayToken,
    int? relayUdpPort,
  }) =>
      PairedHost(
        hostId: hostId,
        name: name ?? this.name,
        ip: ip ?? this.ip,
        port: port ?? this.port,
        token: token ?? this.token,
        lastConnectedAt: lastConnectedAt ?? this.lastConnectedAt,
        relayEnabled: relayEnabled ?? this.relayEnabled,
        relayUrl: relayUrl ?? this.relayUrl,
        relayToken: relayToken ?? this.relayToken,
        relayUdpPort: relayUdpPort ?? this.relayUdpPort,
      );

  Map<String, dynamic> toJson() => {
        'hostId': hostId,
        'name': name,
        'ip': ip,
        'port': port,
        'token': token,
        'lastConnectedAt': lastConnectedAt,
        'relayEnabled': relayEnabled,
        'relayUrl': relayUrl,
        'relayToken': relayToken,
        'relayUdpPort': relayUdpPort,
      };

  factory PairedHost.fromJson(Map<String, dynamic> m) => PairedHost(
        hostId: (m['hostId'] ?? '').toString(),
        name: (m['name'] ?? 'DeskHub').toString(),
        ip: (m['ip'] ?? '').toString(),
        port: (m['port'] as num?)?.toInt() ?? 8765,
        token: (m['token'] ?? '').toString(),
        lastConnectedAt: (m['lastConnectedAt'] as num?)?.toInt() ?? 0,
        relayEnabled: m['relayEnabled'] == true,
        relayUrl: (m['relayUrl'] ?? '').toString(),
        relayToken: (m['relayToken'] ?? '').toString(),
        relayUdpPort: (m['relayUdpPort'] as num?)?.toInt() ?? 8096,
      );
}

class DiscoveredHost {
  const DiscoveredHost({
    required this.hostId,
    required this.name,
    required this.ip,
    this.port = 8765,
    required this.version,
    required this.lastSeenMs,
  });

  final String hostId;
  final String name;
  final String ip;
  final int port;
  final String version;
  final int lastSeenMs;
}

class ParsedQrPayload {
  const ParsedQrPayload({
    required this.host,
    this.port = 8765,
    this.hostId = '',
    this.name = '',
    this.pairToken = '',
  });

  final String host;
  final int port;
  final String hostId;
  final String name;
  final String pairToken;
}

class VoiceBridgeState {
  const VoiceBridgeState({
    this.listening = false,
    this.talking = false,
    this.autoMic = false,
    this.appRecording = false,
    this.useKeys = true,
    this.shortcut = 'Alt+Q',
    this.output = 'CABLE Input',
    this.volume = 100,
  });

  final bool listening;
  final bool talking;
  final bool autoMic;
  final bool appRecording;
  final bool useKeys;
  final String shortcut;
  final String output;
  final int volume;

  factory VoiceBridgeState.fromJson(Map<String, dynamic> m) => VoiceBridgeState(
        listening: m['listening'] == true,
        talking: m['talking'] == true,
        autoMic: m['autoMic'] == true,
        appRecording: m['appRecording'] == true,
        useKeys: m['useKeys'] != false,
        shortcut: (m['shortcut'] ?? 'Alt+Q').toString(),
        output: (m['output'] ?? 'CABLE Input').toString(),
        volume: (m['volume'] as num?)?.toInt() ?? 100,
      );
}

class TelemetrySnapshot {
  const TelemetrySnapshot({
    this.cpu,
    this.gpu,
    this.memory,
    this.cpuTemp,
    this.gpuTemp,
    this.down,
    this.up,
    this.usedGiB,
    this.totalGiB,
    this.cpuName = '',
    this.gpuName = '',
  });

  final double? cpu;
  final double? gpu;
  final double? memory;
  final double? cpuTemp;
  final double? gpuTemp;
  final double? down;
  final double? up;
  final double? usedGiB;
  final double? totalGiB;
  final String cpuName;
  final String gpuName;

  factory TelemetrySnapshot.fromJson(Map<String, dynamic> m) =>
      TelemetrySnapshot(
        cpu: (m['cpu'] as num?)?.toDouble(),
        gpu: (m['gpu'] as num?)?.toDouble(),
        memory: (m['memory'] as num?)?.toDouble(),
        cpuTemp: (m['cpuTemp'] as num?)?.toDouble(),
        gpuTemp: (m['gpuTemp'] as num?)?.toDouble(),
        down: (m['down'] as num?)?.toDouble(),
        up: (m['up'] as num?)?.toDouble(),
        usedGiB: (m['usedGiB'] as num?)?.toDouble(),
        totalGiB: (m['totalGiB'] as num?)?.toDouble(),
        cpuName: (m['cpuName'] ?? '').toString(),
        gpuName: (m['gpuName'] ?? '').toString(),
      );
}

class AiQuotaModel {
  const AiQuotaModel({
    this.codex5h,
    this.codexWeek,
    this.gemini5h,
    this.geminiWeek,
  });

  final int? codex5h;
  final int? codexWeek;
  final int? gemini5h;
  final int? geminiWeek;

  factory AiQuotaModel.fromJson(Map<String, dynamic> m) => AiQuotaModel(
        codex5h: (m['codex5h'] as num?)?.toInt(),
        codexWeek: (m['codexWeek'] as num?)?.toInt(),
        gemini5h: (m['gemini5h'] as num?)?.toInt(),
        geminiWeek: (m['geminiWeek'] as num?)?.toInt(),
      );
}

class AiSessionRow {
  const AiSessionRow({
    this.key = '',
    required this.source,
    required this.label,
    required this.title,
    required this.state,
    required this.clock,
    required this.time,
    this.questions = 0,
    this.activity = '',
    this.project = '',
    this.model = '',
    this.canReply = false,
  });

  final String key;
  final String source;
  final String label;
  final String title;
  final String state;
  final String clock;
  final int time;
  final int questions;
  final String activity;
  final String project;
  final String model;
  final bool canReply;

  bool get isWaiting => state == '待确认';
  bool get isRunning => state == '运行中';

  /// Underlying provider name (e.g. "Codex" from "Orca · Codex", or source itself).
  String get provider {
    final sep = label.indexOf('·');
    if (sep >= 0) {
      final tail = label.substring(sep + 1).trim();
      if (tail.isNotEmpty) return tail;
    }
    return source;
  }

  factory AiSessionRow.fromJson(Map<String, dynamic> m) => AiSessionRow(
        key: (m['key'] ?? '').toString(),
        source: (m['source'] ?? '').toString(),
        label: (m['label'] ?? '').toString(),
        title: (m['title'] ?? '').toString(),
        state: (m['state'] ?? '').toString(),
        clock: (m['clock'] ?? '—').toString(),
        time: (m['time'] as num?)?.toInt() ?? 0,
        questions: (m['questions'] as num?)?.toInt() ?? 0,
        activity: (m['activity'] ?? '').toString(),
        project: (m['project'] ?? '').toString(),
        model: (m['model'] ?? '').toString(),
        canReply: m['canReply'] == true,
      );
}

class AiLaunchWorkspace {
  const AiLaunchWorkspace({
    required this.id,
    required this.name,
    required this.path,
    required this.branch,
  });

  final String id;
  final String name;
  final String path;
  final String branch;

  factory AiLaunchWorkspace.fromJson(Map<String, dynamic> m) => AiLaunchWorkspace(
        id: (m['id'] ?? '').toString(),
        name: (m['name'] ?? '').toString(),
        path: (m['path'] ?? '').toString(),
        branch: (m['branch'] ?? '').toString(),
      );
}

class AiLaunchModel {
  const AiLaunchModel({
    required this.id,
    required this.label,
    required this.isDefault,
    required this.efforts,
    required this.defaultEffort,
  });

  final String id;
  final String label;
  final bool isDefault;
  final List<String> efforts;
  final String defaultEffort;

  factory AiLaunchModel.fromJson(Map<String, dynamic> m) => AiLaunchModel(
        id: (m['id'] ?? '').toString(),
        label: (m['label'] ?? '').toString(),
        isDefault: m['isDefault'] == true,
        efforts: (m['efforts'] is List)
            ? (m['efforts'] as List).map((e) => e.toString()).where((e) => e.isNotEmpty).toList()
            : const [],
        defaultEffort: (m['defaultEffort'] ?? '').toString(),
      );
}

class AiLaunchAgent {
  const AiLaunchAgent({
    required this.id,
    required this.name,
    required this.isDefault,
    required this.models,
  });

  final String id;
  final String name;
  final bool isDefault;
  final List<AiLaunchModel> models;

  factory AiLaunchAgent.fromJson(Map<String, dynamic> m) => AiLaunchAgent(
        id: (m['id'] ?? '').toString(),
        name: (m['name'] ?? '').toString(),
        isDefault: m['isDefault'] == true,
        models: (m['models'] is List)
            ? (m['models'] as List).whereType<Map<String, dynamic>>().map(AiLaunchModel.fromJson).toList()
            : const [],
      );
}

class AiLaunchCatalog {
  const AiLaunchCatalog({
    required this.orcaAvailable,
    required this.codexAvailable,
    required this.antigravityAvailable,
    required this.workspaces,
    required this.orcaAgents,
    required this.codexModels,
    required this.antigravityModels,
  });

  final bool orcaAvailable;
  final bool codexAvailable;
  final bool antigravityAvailable;
  final List<AiLaunchWorkspace> workspaces;
  final List<AiLaunchAgent> orcaAgents;
  final List<AiLaunchModel> codexModels;
  final List<AiLaunchModel> antigravityModels;

  factory AiLaunchCatalog.fromJson(Map<String, dynamic> m) => AiLaunchCatalog(
        orcaAvailable: m['orcaAvailable'] == true,
        codexAvailable: m['codexAvailable'] == true,
        antigravityAvailable: m['antigravityAvailable'] == true,
        workspaces: (m['workspaces'] is List)
            ? (m['workspaces'] as List).whereType<Map<String, dynamic>>().map(AiLaunchWorkspace.fromJson).toList()
            : const [],
        orcaAgents: (m['orcaAgents'] is List)
            ? (m['orcaAgents'] as List).whereType<Map<String, dynamic>>().map(AiLaunchAgent.fromJson).toList()
            : const [],
        codexModels: (m['codexModels'] is List)
            ? (m['codexModels'] as List).whereType<Map<String, dynamic>>().map(AiLaunchModel.fromJson).toList()
            : const [],
        antigravityModels: (m['antigravityModels'] is List)
            ? (m['antigravityModels'] as List).whereType<Map<String, dynamic>>().map(AiLaunchModel.fromJson).toList()
            : const [],
      );
}

class AiPromptOption {
  const AiPromptOption({
    required this.id,
    required this.label,
    this.description = '',
    this.recommended = false,
    this.intent = '',
  });

  final String id;
  final String label;
  final String description;
  final bool recommended;
  final String intent; // '' | 'allow_once' | 'allow_always' | 'reject_once'

  factory AiPromptOption.fromJson(Map<String, dynamic> m) => AiPromptOption(
        id: (m['id'] ?? '').toString(),
        label: (m['label'] ?? '').toString(),
        description: (m['description'] ?? '').toString(),
        recommended: m['recommended'] == true,
        intent: (m['intent'] ?? '').toString(),
      );
}

class AiPromptQuestion {
  const AiPromptQuestion({
    required this.id,
    required this.header,
    required this.question,
    this.multiSelect = false,
    this.allowOther = false,
    this.skippable = true,
    this.options = const [],
    this.selectedOptionIds = const [],
    this.selectedOther = '',
  });

  final String id;
  final String header;
  final String question;
  final bool multiSelect;
  final bool allowOther;
  final bool skippable;
  final List<AiPromptOption> options;
  final List<String> selectedOptionIds;
  final String selectedOther;

  List<String> get selectedLabels {
    final byId = {for (final o in options) o.id: o.label};
    final out = <String>[];
    for (final sid in selectedOptionIds) {
      final lbl = byId[sid];
      if (lbl != null && lbl.isNotEmpty) out.add(lbl);
    }
    if (selectedOther.trim().isNotEmpty) out.add(selectedOther.trim());
    return out;
  }

  factory AiPromptQuestion.fromJson(Map<String, dynamic> m) => AiPromptQuestion(
        id: (m['id'] ?? 'q1').toString(),
        header: (m['header'] ?? '').toString(),
        question: (m['question'] ?? '').toString(),
        multiSelect: m['multiSelect'] == true,
        allowOther: m['allowOther'] == true,
        skippable: m['skippable'] != false,
        options: (m['options'] is List)
            ? (m['options'] as List).whereType<Map<String, dynamic>>().map(AiPromptOption.fromJson).toList()
            : const [],
        selectedOptionIds: (m['selectedOptionIds'] is List)
            ? (m['selectedOptionIds'] as List).map((e) => e.toString()).where((e) => e.isNotEmpty).toList()
            : const [],
        selectedOther: (m['selectedOther'] ?? '').toString(),
      );
}

class AiInteractivePrompt {
  const AiInteractivePrompt({
    required this.promptKind,
    required this.itemId,
    this.revision = 0,
    this.resolved = false,
    this.title = '',
    this.description = '',
    this.questions = const [],
  });

  final String promptKind; // 'question' | 'approval'
  final String itemId;
  final int revision;
  final bool resolved;
  final String title;
  final String description;
  final List<AiPromptQuestion> questions;

  bool get isApproval => promptKind == 'approval';

  factory AiInteractivePrompt.fromJson(Map<String, dynamic> m) => AiInteractivePrompt(
        promptKind: (m['promptKind'] ?? 'question').toString(),
        itemId: (m['itemId'] ?? '').toString(),
        revision: (m['revision'] as num?)?.toInt() ?? 0,
        resolved: m['resolved'] == true,
        title: (m['title'] ?? '').toString(),
        description: (m['description'] ?? '').toString(),
        questions: (m['questions'] is List)
            ? (m['questions'] as List).whereType<Map<String, dynamic>>().map(AiPromptQuestion.fromJson).toList()
            : const [],
      );
}

class AiSessionActivityEntry {
  const AiSessionActivityEntry({
    required this.kind,
    required this.title,
    required this.detail,
    required this.output,
    required this.status,
    required this.timestamp,
    this.prompt,
  });

  final String kind; // command | tool | edit | question | message
  final String title;
  final String detail;
  final String output;
  final String status; // running | waiting | done | failed
  final int timestamp;
  final AiInteractivePrompt? prompt;

  factory AiSessionActivityEntry.fromJson(Map<String, dynamic> m) =>
      AiSessionActivityEntry(
        kind: (m['kind'] ?? 'tool').toString(),
        title: (m['title'] ?? '').toString(),
        detail: (m['detail'] ?? '').toString(),
        output: (m['output'] ?? '').toString(),
        status: (m['status'] ?? 'done').toString(),
        timestamp: (m['timestamp'] as num?)?.toInt() ?? 0,
        prompt: m['prompt'] is Map<String, dynamic>
            ? AiInteractivePrompt.fromJson(m['prompt'] as Map<String, dynamic>)
            : null,
      );
}

class AiAttachmentPreview {
  const AiAttachmentPreview({
    required this.path,
    required this.ok,
    required this.isImage,
    required this.name,
    required this.size,
    this.bytes,
    this.textSnippet = '',
    this.error = '',
    this.isFull = false,
    this.missing = false,
  });

  final String path;
  final bool ok;
  final bool isImage;
  final String name;
  final int size;
  final Uint8List? bytes;
  final String textSnippet;
  final String error;
  final bool isFull;
  final bool missing;
}

class AiSessionVisual {
  const AiSessionVisual({
    required this.file,
    required this.ok,
    this.html = '',
    this.size = 0,
    this.error = '',
  });

  final String file;
  final bool ok;
  final String html;
  final int size;
  final String error;
}

class AiSessionFileDiff {
  const AiSessionFileDiff({
    required this.fileName,
    required this.path,
    required this.added,
    required this.removed,
    required this.diffText,
  });

  final String fileName;
  final String path;
  final int added;
  final int removed;
  final String diffText;

  factory AiSessionFileDiff.fromJson(Map<String, dynamic> m) =>
      AiSessionFileDiff(
        fileName: (m['fileName'] ?? '').toString(),
        path: (m['path'] ?? '').toString(),
        added: (m['added'] as num?)?.toInt() ?? 0,
        removed: (m['removed'] as num?)?.toInt() ?? 0,
        diffText: (m['diffText'] ?? '').toString(),
      );
}

class AiQueuedMessage {
  const AiQueuedMessage({
    required this.id,
    required this.text,
    this.state = 'waiting',
    this.mode = 'queue',
    this.timestamp = 0,
    this.imageCount = 0,
    this.reason = '',
    this.targetAgent = '',
    this.managed = false,
    this.optimistic = false,
  });

  final String id;
  final String text;
  final String state; // waiting | paused | returned | sending
  final String mode; // queue | steer
  final int timestamp;
  final int imageCount;
  final String reason;
  final String targetAgent;
  final bool managed;
  final bool optimistic;

  bool get isReturned => state == 'returned';
  bool get isPaused => state == 'paused';
  bool get isSending => state == 'sending';
  bool get isSteer => mode == 'steer';

  AiQueuedMessage copyWith({
    String? text,
    String? state,
    String? reason,
  }) =>
      AiQueuedMessage(
        id: id,
        text: text ?? this.text,
        state: state ?? this.state,
        mode: mode,
        timestamp: timestamp,
        imageCount: imageCount,
        reason: reason ?? this.reason,
        targetAgent: targetAgent,
        managed: managed,
        optimistic: optimistic,
      );

  factory AiQueuedMessage.fromJson(Map<String, dynamic> m) => AiQueuedMessage(
        id: (m['id'] ?? '').toString(),
        text: (m['text'] ?? '').toString(),
        state: (m['state'] ?? 'waiting').toString(),
        mode: (m['mode'] ?? 'queue').toString(),
        timestamp: (m['timestamp'] as num?)?.toInt() ?? 0,
        imageCount: (m['imageCount'] as num?)?.toInt() ?? 0,
        reason: (m['reason'] ?? '').toString(),
        targetAgent: (m['targetAgent'] ?? '').toString(),
        managed: m['managed'] == true,
      );
}

class AiSessionActivitySnapshot {
  const AiSessionActivitySnapshot({
    required this.key,
    required this.source,
    required this.canReply,
    required this.replyHint,
    required this.items,
    this.files = const [],
    this.hasMore = false,
    this.suggestions = const [],
    this.queued = const [],
  });

  final String key;
  final String source;
  final bool canReply;
  final String replyHint;
  final List<AiSessionActivityEntry> items;
  final List<AiSessionFileDiff> files;
  final bool hasMore;
  final List<String> suggestions;
  final List<AiQueuedMessage> queued;

  factory AiSessionActivitySnapshot.fromJson(Map<String, dynamic> m) =>
      AiSessionActivitySnapshot(
        key: (m['key'] ?? '').toString(),
        source: (m['source'] ?? '').toString(),
        canReply: m['canReply'] == true,
        replyHint: (m['replyHint'] ?? '').toString(),
        items: (m['items'] is List)
            ? (m['items'] as List)
                .whereType<Map<String, dynamic>>()
                .map(AiSessionActivityEntry.fromJson)
                .toList()
            : const [],
        files: (m['files'] is List)
            ? (m['files'] as List)
                .whereType<Map<String, dynamic>>()
                .map(AiSessionFileDiff.fromJson)
                .toList()
            : const [],
        hasMore: m['hasMore'] == true,
        suggestions: (m['suggestions'] is List)
            ? (m['suggestions'] as List)
                .map((e) => e.toString().trim())
                .where((e) => e.isNotEmpty)
                .toList()
            : const [],
        queued: (m['queued'] is List)
            ? (m['queued'] as List)
                .whereType<Map<String, dynamic>>()
                .map(AiQueuedMessage.fromJson)
                .where((q) => q.text.trim().isNotEmpty || q.imageCount > 0)
                .toList()
            : const [],
      );
}

class AiCompletionItem {
  const AiCompletionItem({
    required this.kind,
    required this.section,
    required this.label,
    required this.description,
    required this.insertText,
    this.badge = '',
  });

  final String kind; // command | skill | bot | file
  final String section; // 命令 | 技能 | Bots | 文件
  final String label;
  final String description;
  final String insertText;
  final String badge;

  factory AiCompletionItem.fromJson(Map<String, dynamic> m) => AiCompletionItem(
        kind: (m['kind'] ?? 'command').toString(),
        section: (m['section'] ?? '命令').toString(),
        label: (m['label'] ?? '').toString(),
        description: (m['description'] ?? '').toString(),
        insertText: (m['insertText'] ?? '').toString(),
        badge: (m['badge'] ?? '').toString(),
      );
}

class AiCompletionResult {
  const AiCompletionResult({
    required this.key,
    required this.mode,
    required this.query,
    this.workspace = '',
    this.items = const [],
  });

  final String key;
  final String mode; // slash | mention | skill
  final String query;
  final String workspace;
  final List<AiCompletionItem> items;

  factory AiCompletionResult.fromJson(Map<String, dynamic> m) => AiCompletionResult(
        key: (m['key'] ?? '').toString(),
        mode: (m['mode'] ?? 'slash').toString(),
        query: (m['query'] ?? '').toString(),
        workspace: (m['workspace'] ?? '').toString(),
        items: (m['items'] is List)
            ? (m['items'] as List)
                .whereType<Map<String, dynamic>>()
                .map(AiCompletionItem.fromJson)
                .where((it) => it.label.isNotEmpty)
                .toList()
            : const [],
      );
}

class TransferRecord {
  const TransferRecord({
    required this.id,
    required this.direction,
    required this.name,
    required this.size,
    required this.mime,
    required this.timestamp,
    this.source = 'file',
    this.downloadUrl = '',
    this.thumbUrl = '',
    this.localPath,
  });

  final String id;
  final String direction; // phone_to_pc | pc_to_phone
  final String name;
  final int size;
  final String mime;
  final int timestamp;
  final String source;
  final String downloadUrl;
  final String thumbUrl;
  final String? localPath;

  TransferRecord copyWith({
    String? name,
    String? localPath,
    bool clearLocalPath = false,
    String? thumbUrl,
  }) =>
      TransferRecord(
        id: id,
        direction: direction,
        name: name ?? this.name,
        size: size,
        mime: mime,
        timestamp: timestamp,
        source: source,
        downloadUrl: downloadUrl,
        thumbUrl: thumbUrl ?? this.thumbUrl,
        localPath: clearLocalPath ? null : (localPath ?? this.localPath),
      );

  Map<String, dynamic> toJson() => {
        'id': id,
        'direction': direction,
        'name': name,
        'size': size,
        'mime': mime,
        'timestamp': timestamp,
        'source': source,
        'downloadUrl': downloadUrl,
        if (thumbUrl.isNotEmpty) 'thumbUrl': thumbUrl,
        if (localPath != null) 'localPath': localPath,
      };

  factory TransferRecord.fromJson(Map<String, dynamic> m) => TransferRecord(
        id: (m['id'] ?? '').toString(),
        direction: (m['direction'] ?? 'phone_to_pc').toString(),
        name: (m['name'] ?? '').toString(),
        size: (m['size'] as num?)?.toInt() ?? 0,
        mime: (m['mime'] ?? 'application/octet-stream').toString(),
        timestamp: (m['timestamp'] as num?)?.toInt() ?? 0,
        source: (m['source'] ?? 'file').toString(),
        downloadUrl: (m['downloadUrl'] ?? '').toString(),
        thumbUrl: (m['thumbUrl'] ?? '').toString(),
        localPath: m['localPath']?.toString(),
      );
}

enum TransferTaskStatus { queued, transferring, completed, failed }

class TransferTask {
  const TransferTask({
    required this.id,
    required this.name,
    required this.direction,
    required this.source,
    required this.totalBytes,
    this.transferredBytes = 0,
    this.bytesPerSec = 0,
    this.status = TransferTaskStatus.queued,
    this.error,
    this.note,
    this.localPath,
    this.remoteId = '',
    this.downloadUrl = '',
    this.thumbUrl = '',
  });

  final String id;
  final String name;
  final String direction; // phone_to_pc | pc_to_phone
  final String source; // file | photo | scan | screenshot | share
  final int totalBytes;
  final int transferredBytes;
  final double bytesPerSec;
  final TransferTaskStatus status;
  final String? error;
  final String? note;
  final String? localPath;
  final String remoteId;
  final String downloadUrl;
  final String thumbUrl;

  double get fraction {
    if (status == TransferTaskStatus.completed) return 1.0;
    if (status == TransferTaskStatus.queued || totalBytes <= 0) return 0.0;
    return (transferredBytes / totalBytes).clamp(0.0, 1.0);
  }

  TransferTask copyWith({
    String? name,
    int? transferredBytes,
    double? bytesPerSec,
    TransferTaskStatus? status,
    String? error,
    bool clearError = false,
    String? note,
    bool clearNote = false,
    String? localPath,
  }) =>
      TransferTask(
        id: id,
        name: name ?? this.name,
        direction: direction,
        source: source,
        totalBytes: totalBytes,
        transferredBytes: transferredBytes ?? this.transferredBytes,
        bytesPerSec: bytesPerSec ?? this.bytesPerSec,
        status: status ?? this.status,
        error: clearError ? null : (error ?? this.error),
        note: clearNote ? null : (note ?? this.note),
        localPath: localPath ?? this.localPath,
        remoteId: remoteId,
        downloadUrl: downloadUrl,
        thumbUrl: thumbUrl,
      );
}

class MacroItem {
  const MacroItem({
    required this.id,
    required this.label,
    required this.action,
    required this.payload,
  });

  final String id;
  final String label;
  final String action;
  final String payload;

  factory MacroItem.fromJson(Map<String, dynamic> m) => MacroItem(
        id: (m['id'] ?? '').toString(),
        label: (m['label'] ?? '').toString(),
        action: (m['action'] ?? '').toString(),
        payload: (m['payload'] ?? '').toString(),
      );
}

class AssistantInfoModel {
  const AssistantInfoModel({
    this.configured = false,
    this.mode = '未获取',
    this.role = '邻家伙伴',
    this.voice = '冰糖',
    this.model = '',
  });

  final bool configured;
  final String mode;
  final String role;
  final String voice;
  final String model;

  factory AssistantInfoModel.fromJson(Map<String, dynamic> m) =>
      AssistantInfoModel(
        configured: m['configured'] == true,
        mode: (m['mode'] ?? '').toString(),
        role: (m['role'] ?? '邻家伙伴').toString(),
        voice: (m['voice'] ?? '冰糖').toString(),
        model: (m['model'] ?? '').toString(),
      );
}

class ChatTurn {
  const ChatTurn({
    required this.question,
    required this.answer,
    required this.elapsedMs,
    this.warning,
  });

  final String question;
  final String answer;
  final int elapsedMs;
  final String? warning;
}

String formatBytes(int bytes) {
  if (bytes < 1024) return '$bytes B';
  if (bytes < 1024 * 1024) return '${(bytes / 1024).toStringAsFixed(1)} KB';
  if (bytes < 1024 * 1024 * 1024) {
    return '${(bytes / (1024 * 1024)).toStringAsFixed(1)} MB';
  }
  return '${(bytes / (1024 * 1024 * 1024)).toStringAsFixed(2)} GB';
}
