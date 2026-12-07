// =============================================================================
//  PathFinder - ESP32  (firmware 2.1: + pasos y rumbo para navegar sin GPS)
//  Detección inmediata de obstáculos + MPU-6050 (movimiento y caídas) + vibración,
//  conectada por USB a la Raspberry Pi (protocolo en PathFinderLink.h).
//
//  HOY:     MPU-6050 + 2 sensores ultrasónicos "en V" + 2 motores de vibración
//             - Ultrasónico IZQUIERDO: Grove (pin SIG en G27)  -> apunta un poco a la izquierda
//             - Ultrasónico DERECHO:   Grove (pin SIG en G14)  -> apunta un poco a la derecha
//               (si el derecho fuera HC-SR04/SR05: DERECHO_GROVE 0, TRIG G14 y ECHO G35 con divisor)
//             Si los dos ven algo a distancias parecidas, el obstáculo está AL FRENTE.
//  DESPUÉS: 3 sensores VL53L0X (izquierda, frente, derecha) -> USAR_VL53L0X 1
//
//  VIBRACIÓN (dos "idiomas" distintos para no confundirse):
//    - Obstáculo: vibración MANTENIDA en el lado del obstáculo, más fuerte mientras más cerca
//                 (suave a 1,5 m, máxima a 30 cm). Al frente vibran los dos.
//    - Girar:     DOS vibraciones RÁPIDAS en el lado hacia donde hay que doblar
//                 (lo pide la Raspberry durante la navegación).
//
//  Librerías (Arduino IDE > Herramientas > Administrar bibliotecas):
//    - "Adafruit MPU6050"   (instala también Adafruit Unified Sensor y Adafruit BusIO)
//    - "Adafruit_VL53L0X"   (solo cuando activen los VL53L0X)
//  Placa: "ESP32 Dev Module" (paquete esp32 de Espressif)
// =============================================================================

// ============================== CONFIGURACIÓN ================================

#define MOTORES_CONECTADOS 1   // 0 = el LED integrado simula la vibración | 1 = motores reales
#define USAR_VL53L0X       0   // 0 = ultrasónicos (hoy) | 1 = los 3 VL53L0X
#define DEBUG              1   // 1 = imprime el estado legible cada 1 s (la Raspberry lo ignora)

// Todos los pines están en la FILA DE ABAJO de la ESP32 (la fila de 3V3 ... V5),
// porque en la protoboard la otra fila queda sin agujeros libres.

// --- MPU-6050 (I2C: en la ESP32 cualquier pin sirve) ---
#define PIN_SDA 25
#define PIN_SCL 26

// --- Ultrasónicos en V ---
#define PIN_SIG_IZQ  27         // Grove izquierdo (GND VCC NC SIG): el pin SIG dispara y escucha. VCC a 3V3.
#define DERECHO_GROVE 1         // 1 = el derecho también es Grove | 0 = HC-SR04/HC-SR05 (TRIG + ECHO)
#define PIN_SIG_DER  14         // Grove derecho: pin SIG. VCC a 3V3.
#define PIN_TRIG_DER 14         // (solo si DERECHO_GROVE 0) HC-SR04/05: TRIG
#define PIN_ECHO_DER 35         // (solo si DERECHO_GROVE 0) HC-SR04/05: ECHO, con divisor si va a 5V
#define INVERTIR_LADOS 0        // 1 = si los motores/sensores quedaron cruzados (izquierdo <-> derecho)

// --- VL53L0X: pin XSHUT de cada sensor (para darles direcciones I2C distintas) ---
// (al usar los VL53L0X se desconectan los ultrasónicos, así que 14 y 27 quedan libres)
#define XSHUT_IZQ    13
#define XSHUT_FRENTE 14
#define XSHUT_DER    27

// --- Vibración ---
#define PIN_LED 2               // LED azul integrado de la ESP32 DevKit
#if MOTORES_CONECTADOS
  #define PF_MOTOR_IZQ 32       // motor izquierdo (a través de transistor)
  #define PF_MOTOR_DER 33       // motor derecho   (-1 si usan uno solo)
#else
  #define PF_MOTOR_IZQ PIN_LED  // sin motores: el LED muestra lo mismo (brillo = fuerza)
  #define PF_MOTOR_DER -1
#endif

// --- Distancias (cm) y fuerza de la vibración ---
#define DIST_VIBRAR_CM 150      // desde aquí empieza a vibrar (suave)
#define DIST_MAXIMA_CM  30      // a esta distancia o menos vibra al máximo
#define FUERZA_MIN      90      // 0-255: fuerza a 1,5 m. Si el motor no alcanza a girar, súbanla (ej. 120)
#define DIST_ENVIAR_CM 200      // bajo esta distancia se avisa a la Raspberry (que lo dice por voz)
#define DIF_FRENTE_CM   40      // si los 2 sensores ven algo con menos de esta diferencia: está al frente

// =============================================================================

#include "PathFinderLink.h"
#include <Wire.h>
#include <Adafruit_MPU6050.h>
#include <Adafruit_Sensor.h>
#if USAR_VL53L0X
  #include <Adafruit_VL53L0X.h>
#endif

Adafruit_MPU6050 mpu;
bool mpuOk = false;

// Distancias ya clasificadas (cm, -1 = nada): lo que se le cuenta a la Raspberry
int distIzq = -1, distFrente = -1, distDer = -1;
// Lectura filtrada de cada ultrasónico (cm, -1 = nada)
int usIzq = -1, usDer = -1;
// Fuerza actual de cada motor (para el estado legible)
uint8_t fuerzaIzq = 0, fuerzaDer = 0;

unsigned long tImu = 0, tDistancia = 0, tDebug = 0;
bool turnoIzq = true;

int menor(int a, int b) { return a < b ? a : b; }

// Menor distancia válida (-1 = sin lectura)
int menorValida(int a, int b) {
  if (a < 0) return b;
  if (b < 0) return a;
  return menor(a, b);
}

// =============================================================================
//  ULTRASÓNICOS
// =============================================================================

int microsACm(unsigned long us) {
  // Máximo 25 ms de espera (~4 m). 0 = no volvió el eco (nada al frente o fuera de rango)
  if (us == 0) return -1;
  int cm = (int)(us / 58UL);
  return (cm >= 3 && cm <= 400) ? cm : -1;
}

// Grove: el mismo pin SIG primero envía el pulso (salida) y luego escucha el eco (entrada)
int medirGroveCm(int pin) {
  pinMode(pin, OUTPUT);
  digitalWrite(pin, LOW);
  delayMicroseconds(2);
  digitalWrite(pin, HIGH);
  delayMicroseconds(10);
  digitalWrite(pin, LOW);
  pinMode(pin, INPUT);
  return microsACm(pulseIn(pin, HIGH, 25000UL));
}

// HC-SR04 / HC-SR05: un pin dispara (TRIG) y otro escucha (ECHO)
int medirTrigEchoCm(int trig, int echo) {
  digitalWrite(trig, LOW);
  delayMicroseconds(2);
  digitalWrite(trig, HIGH);
  delayMicroseconds(10);
  digitalWrite(trig, LOW);
  return microsACm(pulseIn(echo, HIGH, 25000UL));
}

// Mediana de las últimas 5 lecturas: elimina los saltos falsos típicos del ultrasonido
struct Mediana {
  int v[5] = {999, 999, 999, 999, 999};
  uint8_t pos = 0;

  int agregar(int nueva) {
    v[pos] = (nueva < 0) ? 999 : nueva;   // "sin lectura" cuenta como lejos
    pos = (pos + 1) % 5;

    int o[5];
    for (int i = 0; i < 5; i++) o[i] = v[i];
    for (int i = 1; i < 5; i++) {          // ordenamiento por inserción
      int x = o[i], j = i - 1;
      while (j >= 0 && o[j] > x) { o[j + 1] = o[j]; j--; }
      o[j + 1] = x;
    }
    return (o[2] >= 999) ? -1 : o[2];
  }
};
Mediana medianaIzq, medianaDer;

int medirSensorIzqCm() { return medirGroveCm(PIN_SIG_IZQ); }

int medirSensorDerCm() {
#if DERECHO_GROVE
  return medirGroveCm(PIN_SIG_DER);
#else
  return medirTrigEchoCm(PIN_TRIG_DER, PIN_ECHO_DER);
#endif
}

// Los dos sensores se disparan por turnos (nunca juntos): si no, uno escucharía el eco del otro
void medirUltrasonicos() {
  if (turnoIzq) {
    usIzq = medianaIzq.agregar(INVERTIR_LADOS ? medirSensorDerCm() : medirSensorIzqCm());
  } else {
    usDer = medianaDer.agregar(INVERTIR_LADOS ? medirSensorIzqCm() : medirSensorDerCm());
  }
  turnoIzq = !turnoIzq;

  // ¿De qué lado está? Si los dos lo ven a distancias parecidas, está al frente.
  distIzq = distFrente = distDer = -1;
  bool vi = usIzq > 0, vd = usDer > 0;
  if (vi && vd && abs(usIzq - usDer) <= DIF_FRENTE_CM) {
    distFrente = menor(usIzq, usDer);
  } else if (vi && (!vd || usIzq < usDer)) {
    distIzq = usIzq;
  } else if (vd) {
    distDer = usDer;
  }
}

// =============================================================================
//  VL53L0X x3 (desactivado hasta que lleguen)
// =============================================================================
#if USAR_VL53L0X
Adafruit_VL53L0X loxIzq, loxFrente, loxDer;
bool loxOk[3] = {false, false, false};

void iniciarVL53L0X() {
  // Todos apagados, luego se encienden de a uno y se les da una dirección I2C distinta
  pinMode(XSHUT_IZQ, OUTPUT);  pinMode(XSHUT_FRENTE, OUTPUT);  pinMode(XSHUT_DER, OUTPUT);
  digitalWrite(XSHUT_IZQ, LOW); digitalWrite(XSHUT_FRENTE, LOW); digitalWrite(XSHUT_DER, LOW);
  delay(10);

  digitalWrite(XSHUT_IZQ, HIGH);    delay(10); loxOk[0] = loxIzq.begin(0x30);
  digitalWrite(XSHUT_FRENTE, HIGH); delay(10); loxOk[1] = loxFrente.begin(0x31);
  digitalWrite(XSHUT_DER, HIGH);    delay(10); loxOk[2] = loxDer.begin(0x32);

  if (loxOk[0]) loxIzq.startRangeContinuous(50);
  if (loxOk[1]) loxFrente.startRangeContinuous(50);
  if (loxOk[2]) loxDer.startRangeContinuous(50);

  Serial.printf("VL53L0X izq:%s frente:%s der:%s\n",
                loxOk[0] ? "OK" : "FALLA", loxOk[1] ? "OK" : "FALLA", loxOk[2] ? "OK" : "FALLA");
}

int leerVL53(Adafruit_VL53L0X& lox, bool ok, int anterior) {
  if (!ok || !lox.isRangeComplete()) return anterior;   // sin dato nuevo: se mantiene el anterior
  int mm = lox.readRange();
  return (mm > 30 && mm < 2000) ? mm / 10 : -1;          // >2 m o error = sin obstáculo
}
#endif

// =============================================================================
//  VIBRACIÓN POR OBSTÁCULO (local, inmediata, sin esperar a la Raspberry)
//  Mantenida y proporcional: suave a 1,5 m ... máxima a 30 cm.
// =============================================================================

uint8_t fuerzaPorDistancia(int cm) {
  if (cm < 0 || cm > DIST_VIBRAR_CM) return 0;
  if (cm <= DIST_MAXIMA_CM) return 255;
  long rango = DIST_VIBRAR_CM - DIST_MAXIMA_CM;
  return (uint8_t)(FUERZA_MIN + (255L - FUERZA_MIN) * (DIST_VIBRAR_CM - cm) / rango);
}

void vibracionObstaculos() {
#if USAR_VL53L0X
  // Izquierda: lo de la izquierda o el frente. Derecha: lo de la derecha o el frente.
  fuerzaIzq = fuerzaPorDistancia(menorValida(distIzq, distFrente));
  fuerzaDer = fuerzaPorDistancia(menorValida(distDer, distFrente));
#else
  // En V cada motor sigue a "su" sensor: si el obstáculo está al frente, los dos lo ven y vibran ambos.
  fuerzaIzq = fuerzaPorDistancia(usIzq);
  fuerzaDer = fuerzaPorDistancia(usDer);
#endif

  // Las dos vibraciones rápidas de un giro duran menos de medio segundo: mientras suenan,
  // tienen prioridad; después vuelve sola la vibración del obstáculo.
  if (pf::vibrando()) return;
  pf::fuerza(fuerzaIzq, fuerzaDer);
}

// =============================================================================
//  AVISO A LA RASPBERRY (ella lo dice por voz: "Obstáculo al frente, a 1 metro")
// =============================================================================

// Cuando conecten la cámara con IA, que esta función devuelva lo que detectó
// ("persona", "perro", "gato"...) y su confianza. Hoy solo hay sensores de distancia.
const char* tipoDesdeCamara(float& confianza) {
  confianza = 1.0f;
  return "objeto";
}

void avisarRaspberry() {
  float conf;
  const char* tipo = tipoDesdeCamara(conf);
  if (distFrente > 0 && distFrente < DIST_ENVIAR_CM) pf::enviarObstaculo(distFrente, "frente", tipo, conf);
  else if (distIzq > 0 && distIzq < DIST_ENVIAR_CM)  pf::enviarObstaculo(distIzq, "izquierda", tipo, conf);
  else if (distDer > 0 && distDer < DIST_ENVIAR_CM)  pf::enviarObstaculo(distDer, "derecha", tipo, conf);
}

// =============================================================================

void setup() {
  pf::iniciar();                          // Serial 115200 + pines de vibración + mensaje "hola"
  delay(300);

#if !USAR_VL53L0X && !DERECHO_GROVE
  pinMode(PIN_TRIG_DER, OUTPUT);
  digitalWrite(PIN_TRIG_DER, LOW);
  pinMode(PIN_ECHO_DER, INPUT);
#endif

  Wire.begin(PIN_SDA, PIN_SCL);
  mpuOk = mpu.begin();
  if (mpuOk) {
    mpu.setAccelerometerRange(MPU6050_RANGE_8_G);   // ±8 g: necesario para detectar caídas
    mpu.setGyroRange(MPU6050_RANGE_500_DEG);
    mpu.setFilterBandwidth(MPU6050_BAND_21_HZ);
    Serial.println("MPU6050 OK");
  } else {
    Serial.println("MPU6050 NO ENCONTRADO: revisa SDA=G25, SCL=G26, VCC=3V3 y GND");
  }

#if USAR_VL53L0X
  iniciarVL53L0X();
#endif

  // Señal de "encendido": izquierdo, derecho y los dos juntos (sirve para probar cada motor)
  pf::motores(true, false);  delay(200); pf::motores(false, false); delay(150);
  pf::motores(false, true);  delay(200); pf::motores(false, false); delay(150);
  pf::motores(true, true);   delay(200); pf::motores(false, false);
}

void loop() {
  pf::atenderPi();                        // 1) órdenes de vibración de la Raspberry (siempre)
  unsigned long ahora = millis();

  // 2) MPU-6050 a 50 Hz
  if (mpuOk && ahora - tImu >= 20) {
    tImu = ahora;
    sensors_event_t a, g, temp;
    mpu.getEvent(&a, &g, &temp);
    pf::actualizarImu(a.acceleration.x / 9.80665f,   // m/s² -> g
                      a.acceleration.y / 9.80665f,
                      a.acceleration.z / 9.80665f,
                      g.gyro.x * 57.2958f,             // rad/s -> °/s
                      g.gyro.y * 57.2958f,
                      g.gyro.z * 57.2958f);
  }

  // 3) Distancias
#if USAR_VL53L0X
  distIzq    = leerVL53(loxIzq,    loxOk[0], distIzq);
  distFrente = leerVL53(loxFrente, loxOk[1], distFrente);
  distDer    = leerVL53(loxDer,    loxOk[2], distDer);
  if (ahora - tDistancia >= 60) { tDistancia = ahora; avisarRaspberry(); }
#else
  if (ahora - tDistancia >= 40) {         // un sensor cada 40 ms: ~12 lecturas por segundo cada uno
    tDistancia = ahora;
    medirUltrasonicos();
    avisarRaspberry();
  }
#endif

  // 4) Vibración según cercanía
  vibracionObstaculos();

  // 5) Estado legible para el Monitor Serie (no empieza con '{': la Raspberry lo ignora)
#if DEBUG
  if (ahora - tDebug >= 1000) {
    tDebug = ahora;
    Serial.printf("Estado | sensores izq:%d der:%d cm -> frente:%d izq:%d der:%d | vibra izq:%d der:%d | MPU:%s | %s\n",
                  usIzq, usDer, distFrente, distIzq, distDer, fuerzaIzq, fuerzaDer,
                  mpuOk ? "OK" : "NO", pf::imu().caminando ? "caminando" : "detenido");
  }
#endif
}
