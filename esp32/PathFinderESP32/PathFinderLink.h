// =============================================================================
//  PathFinderLink.h  —  Enlace ESP32 <-> Raspberry Pi por cable USB
//
//  Agregar este archivo a la carpeta del sketch y en el .ino:
//      #include "PathFinderLink.h"
//      setup():  pf::iniciar();
//      loop():   pf::atenderPi();                       // SIEMPRE, en cada vuelta
//                pf::actualizarImu(ax, ay, az, gx, gy, gz);  // ~50 veces por segundo
//                pf::enviarObstaculo(cm, "frente", "persona", 0.82);  // al detectar algo
//
//  Protocolo: una línea JSON por mensaje a 115200 baudios.
//  Los Serial.print de depuración que NO empiecen con '{' la Raspberry los ignora.
// =============================================================================
#pragma once
#include <Arduino.h>
#include <math.h>

// ---------------- Configuración de los motores de vibración ----------------
// Pines de los motores (a través de un transistor o driver, nunca directo al pin).
// Si tienen UN solo motor, dejen PF_MOTOR_DER en -1.
#ifndef PF_MOTOR_IZQ
#define PF_MOTOR_IZQ 25
#endif
#ifndef PF_MOTOR_DER
#define PF_MOTOR_DER 26
#endif

#define PF_FIRMWARE "2.1"

namespace pf {

// =============================================================================
//  1) ENVIAR DATOS A LA RASPBERRY
// =============================================================================

// distanciaCm: distancia del sensor | direccion: "frente", "izquierda" o "derecha"
// tipo: lo que detectó la cámara con IA ("persona", "perro", "gato", "bicicleta"...)
//       o "objeto" si solo lo vio el sensor de distancia | confianza: 0.0 a 1.0
inline void enviarObstaculo(int distanciaCm, const char* direccion, const char* tipo, float confianza) {
  // No inunda el cable: el mismo obstáculo se reenvía solo si se acercó >30 cm o pasaron 1,5 s
  static unsigned long ultimo = 0;
  static int ultimaDist = -1000;
  static char ultimaClave[48] = "";

  char clave[48];
  snprintf(clave, sizeof(clave), "%s|%s", direccion, tipo);
  unsigned long ahora = millis();

  if (strcmp(clave, ultimaClave) == 0 && abs(distanciaCm - ultimaDist) < 30 && ahora - ultimo < 1500)
    return;

  ultimo = ahora;
  ultimaDist = distanciaCm;
  strncpy(ultimaClave, clave, sizeof(ultimaClave) - 1);

  Serial.printf("{\"t\":\"obs\",\"dist\":%d,\"dir\":\"%s\",\"tipo\":\"%s\",\"conf\":%.2f}\n",
                distanciaCm, direccion, tipo, confianza);
}

// =============================================================================
//  2) MPU-6050: ¿camina o está detenido? ¿se cayó?
// =============================================================================
//  ax, ay, az en g (si su librería entrega m/s², dividan por 9.80665)
//  gz en grados por segundo.
//  IMPORTANTE: configuren el MPU-6050 en rango ±8 g (con ±2 g los golpes se saturan
//  y no se detectan las caídas). Ej. Adafruit: mpu.setAccelerometerRange(MPU6050_RANGE_8_G);

struct EstadoImu {
  float media = 1.0f, var = 0.0f;
  // Pasos (para navegar sin GPS: pasos x largo del paso = distancia aproximada)
  unsigned long pasos = 0, ultimoPaso = 0;
  bool sobreUmbral = false;
  // Rumbo: grados girados en total (+ = hacia la derecha). Se calcula alrededor de la gravedad,
  // así sirve aunque el MPU vaya montado de lado, vertical o al revés.
  float grav[3] = {0, 0, 1};
  float rumbo = 0, sesgo = 0;
  unsigned long tAnterior = 0;
  bool caminando = false;
  unsigned long ultimoCambio = 0, ultimoLatido = 0;
  bool enCaidaLibre = false;
  unsigned long inicioLibre = 0, finLibre = 0, impactoEn = 0;
  bool caidaPendiente = false;
};

inline EstadoImu& imu() { static EstadoImu e; return e; }

inline void enviarLatido(float gz) {
  Serial.printf("{\"t\":\"imu\",\"mov\":\"%s\",\"gz\":%.1f,\"pasos\":%lu,\"rumbo\":%.1f}\n",
                imu().caminando ? "caminando" : "detenido", gz, imu().pasos, imu().rumbo);
}

/// ax, ay, az en g | gx, gy, gz en grados por segundo
inline void actualizarImu(float ax, float ay, float az, float gx, float gy, float gz) {
  EstadoImu& e = imu();
  unsigned long ahora = millis();
  float mag = sqrtf(ax * ax + ay * ay + az * az);   // ~1 g en reposo

  // --- Caminando / detenido: cuánto varía la aceleración (desviación estándar móvil) ---
  e.media += 0.05f * (mag - e.media);
  float d = mag - e.media;
  e.var += 0.05f * (d * d - e.var);
  float desv = sqrtf(e.var);

  // --- Pasos: cada paso es un "golpe" hacia arriba en la aceleración (pico sobre la media) ---
  //     Máximo ~3 pasos por segundo; solo cuenta si hay movimiento real (desv).
  if (!e.sobreUmbral && d > 0.10f && desv > 0.05f && ahora - e.ultimoPaso > 300) {
    e.sobreUmbral = true;
    e.ultimoPaso = ahora;
    e.pasos++;
  } else if (e.sobreUmbral && d < 0.02f) {
    e.sobreUmbral = false;
  }

  // --- Rumbo: giro alrededor de la vertical (la gravedad), con corrección de la deriva ---
  for (int i = 0; i < 3; i++) {
    float a = (i == 0) ? ax : (i == 1) ? ay : az;
    e.grav[i] += 0.02f * (a - e.grav[i]);                        // gravedad = aceleración promedio
  }
  float gn = sqrtf(e.grav[0] * e.grav[0] + e.grav[1] * e.grav[1] + e.grav[2] * e.grav[2]);
  if (gn > 0.5f && e.tAnterior != 0) {
    float giroVertical = (gx * e.grav[0] + gy * e.grav[1] + gz * e.grav[2]) / gn;  // °/s (+ = izquierda)
    // Quieto y sin girar: lo que marque el giroscopio es deriva -> se aprende para restarla
    if (desv < 0.03f && fabsf(giroVertical - e.sesgo) < 5.0f) e.sesgo += 0.02f * (giroVertical - e.sesgo);
    float dt = (ahora - e.tAnterior) / 1000.0f;
    if (dt < 0.2f) e.rumbo -= (giroVertical - e.sesgo) * dt;                   // + = derecha
  }
  e.tAnterior = ahora;

  bool camina = e.caminando ? (desv > 0.05f) : (desv > 0.09f);   // histéresis: evita parpadeo
  if (camina != e.caminando && ahora - e.ultimoCambio > 1500) {
    e.caminando = camina;
    e.ultimoCambio = ahora;
    enviarLatido(gz);                                            // aviso inmediato del cambio
  }

  // --- Caída: caída libre (<0,4 g por ≥80 ms) + golpe (>2,3 g) + quietud 2 s después ---
  if (mag < 0.4f) {
    if (!e.enCaidaLibre) { e.enCaidaLibre = true; e.inicioLibre = ahora; }
  } else if (e.enCaidaLibre) {
    e.enCaidaLibre = false;
    if (ahora - e.inicioLibre >= 80) e.finLibre = ahora;
  }

  if (!e.caidaPendiente) {
    bool golpeTrasCaida = e.finLibre != 0 && mag > 2.3f && ahora - e.finLibre < 1000;
    bool golpeMuyFuerte = mag > 3.0f;                            // tropiezo sin caída libre clara
    if (golpeTrasCaida || golpeMuyFuerte) {
      e.caidaPendiente = true;
      e.impactoEn = ahora;
      e.finLibre = 0;
    }
  }
  if (e.finLibre != 0 && ahora - e.finLibre >= 1000) e.finLibre = 0;

  if (e.caidaPendiente && ahora - e.impactoEn > 2000) {
    e.caidaPendiente = false;
    if (desv < 0.06f) Serial.println("{\"t\":\"caida\"}");     // quedó quieto tras el golpe
  }

  // --- Latido cada 1 s: así la Raspberry sabe que la ESP32 sigue conectada ---
  if (ahora - e.ultimoLatido >= 1000) {
    e.ultimoLatido = ahora;
    enviarLatido(gz);
  }
}

// =============================================================================
//  3) VIBRACIÓN: patrones que pide la Raspberry (sin bloquear el loop)
// =============================================================================

struct PasoVib { uint8_t izq; uint8_t der; uint16_t ms; };

#if PF_MOTOR_DER >= 0
// Dos motores. Giros = DOS vibraciones RÁPIDAS solo en ese lado
// (distinto de la vibración mantenida, que significa "obstáculo").
static const PasoVib P_IZQUIERDA[] = {{1,0,120},{0,0,120},{1,0,120}};
static const PasoVib P_DERECHA[]   = {{0,1,120},{0,0,120},{0,1,120}};
static const PasoVib P_VUELTA[]    = {{1,0,200},{0,1,200},{1,0,200},{0,1,200}};
#else
// Un solo motor: izquierda = 1 vibración larga, derecha = 2 cortas, vuelta = 4 cortas
static const PasoVib P_IZQUIERDA[] = {{1,1,600}};
static const PasoVib P_DERECHA[]   = {{1,1,200},{0,0,150},{1,1,200}};
static const PasoVib P_VUELTA[]    = {{1,1,150},{0,0,100},{1,1,150},{0,0,100},{1,1,150},{0,0,100},{1,1,150}};
#endif
static const PasoVib P_RECTO[]   = {{1,1,150}};
static const PasoVib P_CRUCE[]   = {{1,1,100},{0,0,100},{1,1,100},{0,0,100},{1,1,100}};
static const PasoVib P_LLEGADA[] = {{1,1,800}};
static const PasoVib P_ALERTA[]  = {{1,1,80},{0,0,60},{1,1,80},{0,0,60},{1,1,80},{0,0,60},{1,1,80},{0,0,60},{1,1,80}};

struct Vibrador { const PasoVib* pasos = nullptr; uint8_t n = 0, i = 0; unsigned long inicio = 0; };
inline Vibrador& vib() { static Vibrador v; return v; }

/// Fuerza de cada motor de 0 (apagado) a 255 (máximo), con PWM:
/// el pin prende y apaga el transistor muy rápido, y el motor recibe "más o menos" energía.
inline void fuerza(uint8_t izq, uint8_t der) {
#if PF_MOTOR_DER >= 0
  analogWrite(PF_MOTOR_IZQ, izq);
  analogWrite(PF_MOTOR_DER, der);
#else
  analogWrite(PF_MOTOR_IZQ, izq > der ? izq : der);
#endif
}

/// Encendido/apagado completo (lo usan los patrones de la Raspberry)
inline void motores(bool izq, bool der) { fuerza(izq ? 255 : 0, der ? 255 : 0); }

inline void reproducir(const PasoVib* pasos, uint8_t n) {
  Vibrador& v = vib();
  v.pasos = pasos; v.n = n; v.i = 0; v.inicio = millis();
  motores(pasos[0].izq, pasos[0].der);
}

#define PF_PATRON(arr) reproducir(arr, sizeof(arr) / sizeof(arr[0]))

/// True mientras se reproduce un patrón de la Raspberry (por si su código quiere esperar)
inline bool vibrando() { return vib().pasos != nullptr; }

inline void actualizarVibracion() {
  Vibrador& v = vib();
  if (!v.pasos) return;
  if (millis() - v.inicio < v.pasos[v.i].ms) return;
  v.i++;
  if (v.i >= v.n) { v.pasos = nullptr; motores(false, false); return; }
  v.inicio = millis();
  motores(v.pasos[v.i].izq, v.pasos[v.i].der);
}

inline void procesarComando(const String& l) {
  if (l.indexOf("\"cmd\":\"vib\"") < 0) return;
  if      (l.indexOf("\"izquierda\"") >= 0) PF_PATRON(P_IZQUIERDA);
  else if (l.indexOf("\"derecha\"")   >= 0) PF_PATRON(P_DERECHA);
  else if (l.indexOf("\"vuelta\"")    >= 0) PF_PATRON(P_VUELTA);
  else if (l.indexOf("\"recto\"")     >= 0) PF_PATRON(P_RECTO);
  else if (l.indexOf("\"cruce\"")     >= 0) PF_PATRON(P_CRUCE);
  else if (l.indexOf("\"llegada\"")   >= 0) PF_PATRON(P_LLEGADA);
  else if (l.indexOf("\"alerta\"")    >= 0) PF_PATRON(P_ALERTA);
}

// =============================================================================
//  4) INICIO Y ATENCIÓN DE MENSAJES
// =============================================================================

inline void iniciar() {
  Serial.begin(115200);
  pinMode(PF_MOTOR_IZQ, OUTPUT);
#if PF_MOTOR_DER >= 0
  pinMode(PF_MOTOR_DER, OUTPUT);
#endif
  motores(false, false);
  delay(200);
  Serial.printf("{\"t\":\"hola\",\"fw\":\"%s\"}\n", PF_FIRMWARE);
}

/// Llamar en CADA vuelta del loop (lee órdenes de la Raspberry y avanza los patrones)
inline void atenderPi() {
  static String linea;
  while (Serial.available()) {
    char c = (char)Serial.read();
    if (c == '\n') { procesarComando(linea); linea = ""; }
    else if (c != '\r' && linea.length() < 200) linea += c;
  }
  actualizarVibracion();
}

}  // namespace pf
