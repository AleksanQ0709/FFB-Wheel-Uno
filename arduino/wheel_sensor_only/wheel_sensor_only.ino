#define PIN_A 2
#define PIN_B 4
#define RPWM_PIN 9
#define LPWM_PIN 10
#define GAS_PIN A0
#define BRAKE_PIN A1

volatile long encoderCount = 0;
long centerPosition = 0;     
long gameForce = 0;          
unsigned long lastSendMs = 0;

int maxMotorPower = 220;     

// === НАСТРОЙКИ ОГРАНИЧИТЕЛЯ ===
const int MAX_ROTATION_COUNTS = 860; 
const float LIMIT_KP = 2.0;          

char rxBuffer[32];
byte rxIndex = 0;

void setupPWM() {
  TCCR1A = _BV(COM1A1) | _BV(COM1B1) | _BV(WGM11);
  TCCR1B = _BV(WGM13) | _BV(CS10);
  ICR1 = 255; 
}

void readEncoder() {
  if (digitalRead(PIN_A) == digitalRead(PIN_B)) encoderCount++;
  else encoderCount--;
}

void setup() {
  Serial.begin(115200);
  pinMode(PIN_A, INPUT_PULLUP);
  pinMode(PIN_B, INPUT_PULLUP);
  pinMode(GAS_PIN, INPUT);
  pinMode(BRAKE_PIN, INPUT);
  pinMode(RPWM_PIN, OUTPUT);
  pinMode(LPWM_PIN, OUTPUT);
  digitalWrite(RPWM_PIN, LOW);
  digitalWrite(LPWM_PIN, LOW);
  
  setupPWM();
  attachInterrupt(digitalPinToInterrupt(PIN_A), readEncoder, CHANGE);

  noInterrupts();
  centerPosition = encoderCount;
  interrupts();
}

void loop() {
  while (Serial.available() > 0) {
    char c = Serial.read();
    if (c == '\n') {
      rxBuffer[rxIndex] = '\0';
      if (strncmp(rxBuffer, "FFB,", 4) == 0) {
        gameForce = atol(rxBuffer + 4);
      }
      rxIndex = 0;
    } else if (rxIndex < sizeof(rxBuffer) - 1) {
      rxBuffer[rxIndex++] = c;
    }
  }

  long currentPos;
  noInterrupts();
  currentPos = encoderCount;
  interrupts();

  int motorPower = (gameForce * maxMotorPower) / 10000;
  
  if (gameForce > 100 && gameForce < 2500) motorPower = (motorPower * 2.5);
  else if (gameForce < -100 && gameForce > -2500) motorPower = (motorPower * 2.5);

  long offset = currentPos - centerPosition;
  int limitForce = 0;

  if (offset > MAX_ROTATION_COUNTS) {
    limitForce = -((offset - MAX_ROTATION_COUNTS) * LIMIT_KP);
  } 
  else if (offset < -MAX_ROTATION_COUNTS) {
    limitForce = -((offset + MAX_ROTATION_COUNTS) * LIMIT_KP);
  }

  if (limitForce > maxMotorPower) limitForce = maxMotorPower;
  if (limitForce < -maxMotorPower) limitForce = -maxMotorPower;

  if (limitForce != 0) {
    motorPower = limitForce;
  }

  if (motorPower > maxMotorPower) motorPower = maxMotorPower;
  if (motorPower < -maxMotorPower) motorPower = -maxMotorPower;
  
  if (motorPower > 0 && motorPower < 35) motorPower = 35; 
  else if (motorPower < 0 && motorPower > -35) motorPower = -35;

  // === ИНВЕРСИЯ МОТОРА (ИСПРАВЛЕНИЕ ПЕРЕПУТАННЫХ ПРОВОДОВ) ===
  // Если вы перепаяете провода правильно в будущем, просто удалите или закомментируйте эту строку (//)
  motorPower = -motorPower; 

  if (motorPower > 0) {
    analogWrite(LPWM_PIN, 0);
    analogWrite(RPWM_PIN, motorPower);
  } else if (motorPower < 0) {
    analogWrite(RPWM_PIN, 0);
    analogWrite(LPWM_PIN, -motorPower);
  } else {
    analogWrite(RPWM_PIN, 0);
    analogWrite(LPWM_PIN, 0);
  }

  if (millis() - lastSendMs >= 10) {
    int gas = analogRead(GAS_PIN);
    int brake = analogRead(BRAKE_PIN);
    
    Serial.print(currentPos);
    Serial.print(',');
    Serial.print(gas);
    Serial.print(',');
    Serial.println(brake);
    
    lastSendMs = millis();
  }
}