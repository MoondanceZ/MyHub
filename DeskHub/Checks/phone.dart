import 'dart:io';
import 'dart:convert';
import 'dart:typed_data';
import '../../MobileToPcInput/mobile_app/lib/audio_transport.dart';

Future<void> main(List<String> args) async {
  final s=await Socket.connect('127.0.0.1',int.parse(args.first));
  final decoder=AudioFrameDecoder();
  await for (final chunk in s) {
    final frames=decoder.add(chunk);
    if (frames.isEmpty) continue;
    if (frames.single.type!=1 || jsonDecode(utf8.decode(frames.single.payload))['type']!='session-accepted') {
      throw StateError('unexpected greeting');
    }
    void control(String type)=>s.add(AudioTransport.buildFrame(1,utf8.encode(jsonEncode({'type':type}))));
    control('asr-start');
    for (int i=0;i<3;i++){
      final bytes=Uint8List(AudioTransport.streamBufferSize);
      ByteData.sublistView(bytes).setInt16(0,-12000,Endian.little);
      s.add(AudioTransport.buildFrame(2,bytes));
    }
    control('asr-stop');
    await s.flush();
    await s.close();
    return;
  }
  throw StateError('connection closed before greeting');
}
