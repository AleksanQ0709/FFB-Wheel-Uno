// FFB Wheel serial protocol v2 (shared between firmware and PC engine).
//
// Frame layout (both directions):
//   SYNC0 SYNC1 | type (u8) | len (u8) | payload[len] | crc8 (u8)
// CRC8 (poly 0x07, init 0x00) is calculated over: type, len, payload.
//
// All multi-byte values are little-endian.

#pragma once
#include <Arduino.h>

static const uint8_t H2W_SYNC0 = 0xA5;
static const uint8_t H2W_SYNC1 = 0x5A;
static const uint8_t W2H_SYNC0 = 0x5A;
static const uint8_t W2H_SYNC1 = 0xA5;

enum HostMsgType : uint8_t {
  // payload: int16 force (per mille, -1000..1000), uint8 flags (bit0 = motor enable), uint8 seq
  H2W_FORCE = 0x01,
  // payload: int32 limitCounts, uint16 maxPwm, uint8 motorInvert, uint8 encoderInvert,
  //          uint8 minPwm, uint8 stopKp100, uint16 reserved
  H2W_CONFIG = 0x02,
  // payload: uint8 command
  H2W_COMMAND = 0x03,
};

enum WheelMsgType : uint8_t {
  // payload: int32 offset, uint16 gas, uint16 brake, uint8 status
  W2H_STATE = 0x81,
  // payload: uint8 protocolVersion, uint8 fwMajor, uint8 fwMinor, uint8 capabilities
  W2H_INFO = 0x82,
};

enum HostCommand : uint8_t {
  CMD_CENTER = 1,
  CMD_MOTOR_ENABLE = 2,
  CMD_MOTOR_DISABLE = 3,
  CMD_REQUEST_INFO = 4,
};

static const uint8_t STATUS_MOTOR_ENABLED = 0x01;
static const uint8_t STATUS_COMMAND_ACTIVE = 0x02;
static const uint8_t STATUS_CENTER_VALID = 0x04;

static const uint8_t PROTOCOL_VERSION = 2;
static const uint8_t FIRMWARE_MAJOR = 2;
static const uint8_t FIRMWARE_MINOR = 0;
static const uint8_t CAP_SILENT_PWM = 0x01;
static const uint8_t CAP_SOFT_STOP = 0x02;
static const uint8_t CAP_RUNTIME_CONFIG = 0x04;

static const uint8_t MAX_FRAME_PAYLOAD = 16;
static const uint8_t MAX_FRAME_SIZE = 4 + MAX_FRAME_PAYLOAD + 1;

inline uint8_t crc8_bytes(const uint8_t* data, uint8_t len) {
  uint8_t crc = 0;
  for (uint8_t i = 0; i < len; i++) {
    crc ^= data[i];
    for (uint8_t bit = 0; bit < 8; bit++) {
      if (crc & 0x80) {
        crc = (uint8_t)((crc << 1) ^ 0x07);
      } else {
        crc = (uint8_t)(crc << 1);
      }
    }
  }
  return crc;
}

inline void put_u16(uint8_t* p, uint16_t v) {
  p[0] = (uint8_t)(v & 0xFF);
  p[1] = (uint8_t)(v >> 8);
}

inline void put_i32(uint8_t* p, int32_t v) {
  uint32_t u = (uint32_t)v;
  p[0] = (uint8_t)(u & 0xFF);
  p[1] = (uint8_t)((u >> 8) & 0xFF);
  p[2] = (uint8_t)((u >> 16) & 0xFF);
  p[3] = (uint8_t)((u >> 24) & 0xFF);
}

inline int16_t get_i16(const uint8_t* p) {
  return (int16_t)((uint16_t)p[0] | ((uint16_t)p[1] << 8));
}

inline uint16_t get_u16(const uint8_t* p) {
  return (uint16_t)((uint16_t)p[0] | ((uint16_t)p[1] << 8));
}

inline int32_t get_i32(const uint8_t* p) {
  uint32_t u = (uint32_t)p[0] | ((uint32_t)p[1] << 8) | ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24);
  return (int32_t)u;
}
