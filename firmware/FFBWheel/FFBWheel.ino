/*
 * FFBWheel firmware v2.0
 * DIY FFB steering wheel controller (Logitech Formula EX rebuild or any custom base).
 *
 * MCU:      Arduino Uno / Nano (ATmega328P, 16 MHz)
 * Driver:   BTS7960 / HW-039 (RPWM, LPWM, R_EN and L_EN tied to 5 V)
 * Motor:    any brushed DC motor with an appropriate gearbox (wiper, seat, power window, etc.)
 * Encoder:  quadrature optical encoder (only channel A is used as an interrupt, channel B gives direction)
 * Pedals:   2 analog potentiometers (gas, brake)
 *
 * What it does:
 *   - Reads the encoder and pedals at high rate and streams them to the PC (500 Hz).
 *   - Receives a signed force command from the PC (computed by the FFB engine in FFBWheel.exe).
 *   - Drives the motor with silent 31.4 kHz PWM through the BTS7960.
 *   - Enforces software end stops (configurable half-range in encoder counts).
 *   - Has a serial watchdog: if the PC stops sending commands, the motor is disabled in 300 ms.
 *   - Motor starts DISABLED until the PC sends a force frame with the enable flag.
 *
 * Serial: 500000 baud, binary protocol (see protocol.h).
 */

#include "protocol.h"

// ------------------------------------------------------------------ pins
static const uint8_t PIN_ENCODER_A = 2;   // INT0
static const uint8_t PIN_ENCODER_B = 4;
static const uint8_t PIN_DRIVER_RPWM = 9;  // Timer1 A
static const uint8_t PIN_DRIVER_LPWM = 10; // Timer1 B
static const uint8_t PIN_GAS = A0;
static const uint8_t PIN_BRAKE = A1;
static const uint8_t PIN_STATUS_LED = 13;

// ------------------------------------------------------------------ tunables
static const uint32_t STATE_PERIOD_US = 2000;  // 500 Hz telemetry
static const uint16_t WATCHDOG_MS = 300;       // motor off if no force frame for this long

// ------------------------------------------------------------------ state
struct Config {
  int32_t limitCounts;   // half-range of the steering wheel in encoder counts
  uint16_t maxPwm;       // 0..255
  uint8_t motorInvert;   // 0/1
  uint8_t encoderInvert; // 0/1
  uint8_t minPwm;        // static friction compensation, 0..255
  uint8_t stopKp100;     // soft end stop proportional gain * 100
};

static Config g_cfg = { 875, 220, 0, 0, 35, 200 };

static volatile int32_t g_encoderRaw = 0;
static int32_t g_centerRaw = 0;

static int16_t g_forcePermille = 0;
static bool g_motorEnabled = false;
static bool g_linkActive = false;
static uint32_t g_lastForceMs = 0;

static uint32_t g_lastStateUs = 0;
static uint8_t g_rxBuf[MAX_FRAME_SIZE];
static uint8_t g_rxLen = 0;

// ------------------------------------------------------------------ encoder
static inline int32_t readEncoderRaw() {
  noInterrupts();
  int32_t value = g_encoderRaw;
  interrupts();
  return value;
}

static inline int32_t readOffset() {
  int32_t offset = readEncoderRaw() - g_centerRaw;
  return g_cfg.encoderInvert ? -offset : offset;
}

static void encoderIsr() {
  bool a = digitalRead(PIN_ENCODER_A);
  bool b = digitalRead(PIN_ENCODER_B);
  if (a == b) {
    g_encoderRaw++;
  } else {
    g_encoderRaw--;
  }
}

// ------------------------------------------------------------------ PWM
// Timer1: phase-correct PWM, TOP = ICR1 = 255, prescaler 1 -> 16 MHz / (2 * 255) = 31.37 kHz.
// The frequency is above the audible range, so the motor does not whine.
static void setupSilentPwm() {
  TCCR1A = _BV(COM1A1) | _BV(COM1B1) | _BV(WGM11);
  TCCR1B = _BV(WGM13) | _BV(CS10);
  ICR1 = 255;
  OCR1A = 0;
  OCR1B = 0;
  pinMode(PIN_DRIVER_RPWM, OUTPUT);
  pinMode(PIN_DRIVER_LPWM, OUTPUT);
  digitalWrite(PIN_DRIVER_RPWM, LOW);
  digitalWrite(PIN_DRIVER_LPWM, LOW);
}

static void writeMotor(uint8_t pwm, bool forward) {
  if (pwm == 0) {
    analogWrite(PIN_DRIVER_RPWM, 0);
    analogWrite(PIN_DRIVER_LPWM, 0);
    return;
  }
  if (forward) {
    analogWrite(PIN_DRIVER_LPWM, 0);
    analogWrite(PIN_DRIVER_RPWM, pwm);
  } else {
    analogWrite(PIN_DRIVER_RPWM, 0);
    analogWrite(PIN_DRIVER_LPWM, pwm);
  }
}

// ------------------------------------------------------------------ TX
static void sendFrame(uint8_t type, const uint8_t* payload, uint8_t len) {
  if (len > MAX_FRAME_PAYLOAD) return;
  uint8_t frame[MAX_FRAME_SIZE];
  frame[0] = W2H_SYNC0;
  frame[1] = W2H_SYNC1;
  frame[2] = type;
  frame[3] = len;
  for (uint8_t i = 0; i < len; i++) frame[4 + i] = payload[i];
  frame[4 + len] = crc8_bytes(frame + 2, (uint8_t)(2 + len));
  Serial.write(frame, (size_t)(5 + len));
}

static void sendInfo() {
  uint8_t p[4];
  p[0] = PROTOCOL_VERSION;
  p[1] = FIRMWARE_MAJOR;
  p[2] = FIRMWARE_MINOR;
  p[3] = CAP_SILENT_PWM | CAP_SOFT_STOP | CAP_RUNTIME_CONFIG;
  sendFrame(W2H_INFO, p, 4);
}

static void sendState() {
  int32_t offset = readOffset();
  uint16_t gas = (uint16_t)analogRead(PIN_GAS);
  uint16_t brake = (uint16_t)analogRead(PIN_BRAKE);

  uint8_t status = STATUS_CENTER_VALID;
  if (g_motorEnabled) status |= STATUS_MOTOR_ENABLED;
  if (g_linkActive) status |= STATUS_COMMAND_ACTIVE;

  uint8_t p[9];
  put_i32(p + 0, offset);
  put_u16(p + 4, gas);
  put_u16(p + 6, brake);
  p[8] = status;
  sendFrame(W2H_STATE, p, 9);
}

// ------------------------------------------------------------------ RX
static void handleConfig(const uint8_t* p, uint8_t len) {
  if (len < 12) return;
  Config c;
  c.limitCounts = get_i32(p + 0);
  c.maxPwm = get_u16(p + 4);
  c.motorInvert = p[6] ? 1 : 0;
  c.encoderInvert = p[7] ? 1 : 0;
  c.minPwm = p[8];
  c.stopKp100 = p[9];

  if (c.limitCounts < 10) c.limitCounts = 10;
  if (c.limitCounts > 1000000) c.limitCounts = 1000000;
  if (c.maxPwm > 255) c.maxPwm = 255;
  if (c.minPwm > 120) c.minPwm = 120;

  g_cfg = c;
}

static void handleCommand(const uint8_t* p, uint8_t len) {
  if (len < 1) return;
  switch (p[0]) {
    case CMD_CENTER:
      noInterrupts();
      g_centerRaw = g_encoderRaw;
      interrupts();
      break;
    case CMD_MOTOR_ENABLE:
      g_motorEnabled = true;
      break;
    case CMD_MOTOR_DISABLE:
      g_motorEnabled = false;
      g_forcePermille = 0;
      break;
    case CMD_REQUEST_INFO:
      sendInfo();
      break;
    default:
      break;
  }
}

static void handleHostFrame(uint8_t type, const uint8_t* payload, uint8_t len) {
  switch (type) {
    case H2W_FORCE:
      if (len < 4) return;
      g_forcePermille = get_i16(payload);
      if (g_forcePermille > 1000) g_forcePermille = 1000;
      if (g_forcePermille < -1000) g_forcePermille = -1000;
      g_motorEnabled = (payload[2] & 0x01) != 0;
      g_linkActive = true;
      g_lastForceMs = millis();
      break;
    case H2W_CONFIG:
      handleConfig(payload, len);
      sendInfo();
      break;
    case H2W_COMMAND:
      handleCommand(payload, len);
      break;
    default:
      break;
  }
}

static void pollSerial() {
  while (Serial.available() > 0) {
    uint8_t c = (uint8_t)Serial.read();
    if (g_rxLen == 0) {
      if (c == H2W_SYNC0) g_rxBuf[g_rxLen++] = c;
      continue;
    }
    if (g_rxLen == 1) {
      if (c == H2W_SYNC1) {
        g_rxBuf[g_rxLen++] = c;
      } else if (c != H2W_SYNC0) {
        g_rxLen = 0;
      }
      continue;
    }

    if (g_rxLen < sizeof(g_rxBuf)) g_rxBuf[g_rxLen++] = c;
    else { g_rxLen = 0; continue; }

    if (g_rxLen == 4) {
      // header complete: validate payload length before buffering further
      if (g_rxBuf[3] > MAX_FRAME_PAYLOAD) {
        g_rxLen = 0;
        continue;
      }
    }
    if (g_rxLen >= 4) {
      uint8_t expected = (uint8_t)(5 + g_rxBuf[3]);
      if (g_rxLen == expected) {
        uint8_t type = g_rxBuf[2];
        uint8_t len = g_rxBuf[3];
        uint8_t crc = crc8_bytes(g_rxBuf + 2, (uint8_t)(2 + len));
        if (crc == g_rxBuf[expected - 1]) {
          handleHostFrame(type, g_rxBuf + 4, len);
        }
        g_rxLen = 0;
      }
    }
  }
}

// ------------------------------------------------------------------ motor
static void applyMotor() {
  int32_t offset = readOffset();

  int16_t power = 0;
  if (g_motorEnabled && g_linkActive) {
    int32_t pwm = (int32_t)g_forcePermille * (int32_t)g_cfg.maxPwm / 1000;

    // Software end stops: outside the allowed range the stop force overrides the game force.
    int32_t over = 0;
    if (offset > g_cfg.limitCounts) over = offset - g_cfg.limitCounts;
    else if (offset < -g_cfg.limitCounts) over = offset + g_cfg.limitCounts;

    if (over != 0) {
      float stop = -(float)over * ((float)g_cfg.stopKp100 / 100.0f);
      if (stop > (float)g_cfg.maxPwm) stop = (float)g_cfg.maxPwm;
      if (stop < -(float)g_cfg.maxPwm) stop = -(float)g_cfg.maxPwm;
      pwm = (int32_t)stop;
    }

    if (pwm > (int32_t)g_cfg.maxPwm) pwm = g_cfg.maxPwm;
    if (pwm < -(int32_t)g_cfg.maxPwm) pwm = -(int32_t)g_cfg.maxPwm;

    // Static friction compensation: a non-zero command never goes below minPwm.
    if (pwm > 0 && pwm < (int32_t)g_cfg.minPwm) pwm = g_cfg.minPwm;
    if (pwm < 0 && pwm > -(int32_t)g_cfg.minPwm) pwm = -(int32_t)g_cfg.minPwm;

    power = (int16_t)pwm;
  }

  if (g_cfg.motorInvert) power = (int16_t)(-power);

  if (power > 0) writeMotor((uint8_t)power, true);
  else if (power < 0) writeMotor((uint8_t)(-power), false);
  else writeMotor(0, true);
}

// ------------------------------------------------------------------ setup / loop
void setup() {
  Serial.begin(500000);
  pinMode(PIN_ENCODER_A, INPUT_PULLUP);
  pinMode(PIN_ENCODER_B, INPUT_PULLUP);
  pinMode(PIN_GAS, INPUT);
  pinMode(PIN_BRAKE, INPUT);
  pinMode(PIN_STATUS_LED, OUTPUT);

  setupSilentPwm();
  attachInterrupt(digitalPinToInterrupt(PIN_ENCODER_A), encoderIsr, CHANGE);

  // Assume the wheel is centered when the controller is powered on.
  // The PC can re-center at any time with CMD_CENTER.
  g_centerRaw = readEncoderRaw();

  sendInfo();
}

void loop() {
  pollSerial();

  uint32_t nowMs = millis();
  if (g_linkActive && (uint32_t)(nowMs - g_lastForceMs) > WATCHDOG_MS) {
    // PC went silent (game closed, engine stopped, cable pulled): fail safe.
    g_linkActive = false;
    g_motorEnabled = false;
    g_forcePermille = 0;
  }

  applyMotor();

  uint32_t nowUs = micros();
  if ((uint32_t)(nowUs - g_lastStateUs) >= STATE_PERIOD_US) {
    g_lastStateUs = nowUs;
    sendState();
  }

  // Heartbeat LED: solid when the link is alive and the motor is enabled.
  uint32_t now = millis();
  if (g_motorEnabled && g_linkActive) {
    digitalWrite(PIN_STATUS_LED, HIGH);
  } else {
    digitalWrite(PIN_STATUS_LED, ((now / 500) & 1) ? HIGH : LOW);
  }
}
