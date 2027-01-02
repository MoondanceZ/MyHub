#pragma once
#include <Wire.h>
#include <SensorQMI8658.hpp>
#include "pin_config.h"
#include "MotionTracker.h"

namespace motion {
struct Accelerometer : SensorQMI8658 {
  bool configure(){
    // begin() resets the chip. Identify it before writing on the shared bus.
    for(uint8_t address:{QMI8658_L_SLAVE_ADDRESS,QMI8658_H_SLAVE_ADDRESS}){
      Wire.beginTransmission(address);
      Wire.write(uint8_t(0)); // WHO_AM_I
      if(Wire.endTransmission(false)!=0 || Wire.requestFrom(address,size_t(1))!=1 ||
         Wire.read()!=0x05) continue;
      if(begin(Wire,address,IIC_SDA,IIC_SCL) &&
         configAccelerometer(ACC_RANGE_4G,ACC_ODR_31_25Hz,LPF_MODE_0)==0){
        Serial.printf("QMI8658 configured at 0x%02X\n",address);
        return true;
      }
    }
    Serial.println("QMI8658 unavailable, will retry");
    return false;
  }
};
static Accelerometer imu;
static desk::MotionTracker<Accelerometer> tracker(imu);
static auto& orientation=tracker.orientation;

// Shared I2C bus. Run on the main task only, outside audio capture.
inline bool poll(uint32_t now){
  if(!tracker.poll(now)) return false;
  Serial.printf("QMI8658 rotation %u degrees\n",unsigned(orientation.current)*90);
  return true;
}
inline void sleep(){ tracker.sleep(); }
}
