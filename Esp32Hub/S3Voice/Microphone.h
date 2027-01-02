#pragma once
#include <driver/i2s_std.h>
#include <Wire.h>
#include "pin_config.h"
#include "es7210.h"
#include "VoiceProtocol.h"

class Microphone {
 public:
  bool init(es7210_gain_value_t gain) {
    Wire.beginTransmission(ES7210_ADDR);
    if (Wire.endTransmission() != 0) return false;
    audio_hal_codec_config_t config{};
    config.adc_input = AUDIO_HAL_ADC_INPUT_ALL;
    config.codec_mode = AUDIO_HAL_CODEC_MODE_ENCODE;
    config.i2s_iface.mode = AUDIO_HAL_MODE_SLAVE;
    config.i2s_iface.fmt = AUDIO_HAL_I2S_NORMAL;
    config.i2s_iface.samples = AUDIO_HAL_16K_SAMPLES;
    config.i2s_iface.bits = AUDIO_HAL_BIT_LENGTH_16BITS;
    // SDOUT1 goes to GPIO10. Set gain AFTER start, which selects the mics again.
    bool ok = es7210_adc_init(&Wire, &config) == ESP_OK &&
              es7210_adc_config_i2s(config.codec_mode, &config.i2s_iface) == ESP_OK &&
              es7210_adc_ctrl_state(config.codec_mode, AUDIO_HAL_CTRL_START) == ESP_OK &&
              es7210_adc_set_gain(es7210_input_mics_t(ES7210_INPUT_MIC1 | ES7210_INPUT_MIC2), gain) == ESP_OK;
    if (ok) {
      awake = true;
      lastGain = gain;
    }
    return ok;
  }

  void sleep() {
    if (!awake || rx) return;
    if (es7210_adc_ctrl_state(AUDIO_HAL_CODEC_MODE_ENCODE, AUDIO_HAL_CTRL_STOP) == ESP_OK)
      awake = false;
  }

  bool wake(es7210_gain_value_t gain) {
    lastGain = gain;
    return awake || init(gain);
  }

  bool start() {
    if (!awake && !init(lastGain)) return false;
    i2s_chan_config_t chan = I2S_CHANNEL_DEFAULT_CONFIG(I2S_NUM_1, I2S_ROLE_MASTER);
    chan.dma_desc_num = 12;
    chan.dma_frame_num = blockFrames;
    if (i2s_new_channel(&chan, nullptr, &rx) != ESP_OK) return false;
    i2s_std_config_t cfg{};
    cfg.clk_cfg = I2S_STD_CLK_DEFAULT_CONFIG(voice::rate);
    cfg.slot_cfg = I2S_STD_PHILIPS_SLOT_DEFAULT_CONFIG(I2S_DATA_BIT_WIDTH_16BIT, I2S_SLOT_MODE_STEREO);
    cfg.gpio_cfg.mclk = gpio_num_t(PIN_ES7210_MCLK);
    cfg.gpio_cfg.bclk = gpio_num_t(PIN_ES7210_BCLK);
    cfg.gpio_cfg.ws = gpio_num_t(PIN_ES7210_LRCK);
    cfg.gpio_cfg.dout = I2S_GPIO_UNUSED;
    cfg.gpio_cfg.din = gpio_num_t(PIN_ES7210_DIN);
    if (i2s_channel_init_std_mode(rx, &cfg) != ESP_OK || i2s_channel_enable(rx) != ESP_OK) {
      i2s_del_channel(rx);
      rx = nullptr;
      return false;
    }
    return true;
  }
  bool read() {
    if(!rx) return false;
    size_t filled=0;
    for(int attempt=0;attempt<2;++attempt){
      size_t bytes=0;
      auto result=i2s_channel_read(rx,reinterpret_cast<uint8_t*>(stereo)+filled,sizeof(stereo)-filled,&bytes,90);
      if(result!=ESP_OK && result!=ESP_ERR_TIMEOUT) return false;
      filled+=bytes;
      if(filled==sizeof(stereo)) return true;
    }
    return false;
  }
  void stop() {
    if (rx) {
      i2s_channel_disable(rx);
      i2s_del_channel(rx);  // drop DMA backlog so it cannot enter the next press
      rx = nullptr;
    }
    memset(stereo, 0, sizeof(stereo));
  }
  static constexpr size_t blockFrames = voice::rate / 100;
  int16_t stereo[2 * blockFrames]{};
 private:
  i2s_chan_handle_t rx = nullptr;
  bool awake = false;
  es7210_gain_value_t lastGain = GAIN_24DB;
};
