#pragma once
#include <driver/i2s_std.h>
#include "es8311.h"
#include "pin_config.h"
#include "AlertTone.h"
#include "SpeechBuffer.h"

// Main loop only. Release the shared clocks before ES7210 capture.
namespace chime {
static i2s_chan_handle_t tx=nullptr;
static bool running=false, speaking=false;
static size_t offset=0;
static uint32_t drain=0;
static AlertTone tone;
static SpeechMeter meter;
static int16_t stereo[frames*2];

inline void stop(){
  if(speaking) memset(stereo,0,sizeof(stereo));
  meter={}; speaking=false; offset=0; drain=0;
  if(!tx) return;
  digitalWrite(PA,LOW);
  if(es8311_handle_t codec=es8311_create(0,ES8311_ADDRESS_0)){
    es8311_standby(codec);
    es8311_delete(codec);
  }
  if(running) i2s_channel_disable(tx);
  i2s_del_channel(tx);
  running=false;
  tx=nullptr;
}
inline bool failed(const char* stage,esp_err_t err){
  Serial.printf("Speaker %s: %s\n",stage,esp_err_to_name(err));
  stop();
  return false;
}
inline bool setup(){
  i2s_chan_config_t channel=I2S_CHANNEL_DEFAULT_CONFIG(I2S_NUM_1,I2S_ROLE_MASTER);
  channel.dma_desc_num=buffers;
  channel.dma_frame_num=frames;
  channel.auto_clear=true;
  esp_err_t err=i2s_new_channel(&channel,&tx,nullptr);
  if(err!=ESP_OK) return failed("allocate",err);
  i2s_std_config_t cfg{};
  cfg.clk_cfg=I2S_STD_CLK_DEFAULT_CONFIG(16000);
  cfg.slot_cfg=I2S_STD_PHILIPS_SLOT_DEFAULT_CONFIG(I2S_DATA_BIT_WIDTH_16BIT,I2S_SLOT_MODE_STEREO);
  cfg.gpio_cfg.mclk=gpio_num_t(PIN_ES7210_MCLK);
  cfg.gpio_cfg.bclk=gpio_num_t(PIN_ES7210_BCLK);
  cfg.gpio_cfg.ws=gpio_num_t(PIN_ES7210_LRCK);
  cfg.gpio_cfg.dout=gpio_num_t(PIN_ES8311_DOUT);
  cfg.gpio_cfg.din=I2S_GPIO_UNUSED;
  if((err=i2s_channel_init_std_mode(tx,&cfg))!=ESP_OK) return failed("configure",err);
  if((err=i2s_channel_enable(tx))!=ESP_OK) return failed("enable",err);
  running=true;
  es8311_handle_t codec=es8311_create(0,ES8311_ADDRESS_0);
  if(!codec) return failed("allocate codec",ESP_ERR_NO_MEM);
  const es8311_clock_config_t clock={false,false,true,4096000,16000};
  err=es8311_init(codec,&clock,ES8311_RESOLUTION_16,ES8311_RESOLUTION_16);
  if(err==ESP_OK) err=es8311_voice_volume_set(codec,85,nullptr);
  if(err==ESP_OK) err=es8311_voice_mute(codec,false);
  es8311_delete(codec);
  if(err!=ESP_OK) return failed("ES8311",err);
  digitalWrite(PA,HIGH);
  return true;
}
inline bool writeBlock(size_t bytes){
  size_t sent=0;
  esp_err_t err=i2s_channel_write(tx,stereo,bytes,&sent,50);
  return (err==ESP_OK && sent==bytes) || failed("write",err==ESP_OK?ESP_FAIL:err);
}
// Drain starts after the last write, not when the amplifier turns on.
inline bool drained(){
  if(!drain) drain=millis();
  if(millis()-drain<drainMs) return false;
  stop();
  return true;
}
inline bool playingTone(){return tx && !speaking;}
inline bool play(unsigned volume){
  if(speaking) return false;
  if(!volume){stop();return true;}
  if(!tx && !setup()) return false;
  tone={0,volume};
  drain=0;
  return true;
}
inline bool tick(){
  if(!playingTone()) return true;
  if(tone.next(stereo)) return writeBlock(sizeof(stereo));
  drained();
  return true;
}
// Queue one block per loop so touch, TCP and BOOT remain responsive.
inline int speech(const uint8_t* pcm,size_t size,unsigned volume,bool final){
  if(!volume){
    stop();
    if(!final) offset=size; // Release queued PCM even if muted during a reply.
    return final?1:0;
  }
  // The producer may still be waiting for the next SSE packet or phrase.
  if(!final && size-offset<frames*2){delay(1);return 0;}
  if(!speaking){
    size_t resume=offset;
    stop();
    offset=resume;
    if(!setup()) return 3;
    speaking=true;
  }
  if(offset==size) return drained()?1:0;
  size_t n=0;
  uint64_t energy=0;
  const uint8_t* block=pcm+(offset%speech::capacity);
  size_t bytes=speech::contiguous(offset,size);
  while(n<frames && 2*n+1<bytes){
    int sample=int16_t(unsigned(block[2*n]) | (unsigned(block[2*n+1])<<8));
    energy+=sample*sample;
    stereo[n*2]=stereo[n*2+1]=int16_t(sample*int(volume)/100);
    offset+=2; ++n;
  }
  if(!n){stop();return 3;}
  if(!writeBlock(n*4)) return 3;
  meter.update(energy,n);
  return 0;
}
}
