<div align="center">

<img src="docs/logo.png" alt="Logo de PathFinder" width="160">

# PathFinder

**Dispositivo portátil de asistencia a la navegación para personas con discapacidad visual**

![C#](https://img.shields.io/badge/C%23-.NET%2010-512BD4?logo=dotnet&logoColor=white)
![Raspberry Pi](https://img.shields.io/badge/Raspberry%20Pi-4-A22846?logo=raspberrypi&logoColor=white)
![ESP32](https://img.shields.io/badge/ESP32-Arduino-E7352C?logo=espressif&logoColor=white)
![OpenStreetMap](https://img.shields.io/badge/Mapa-OpenStreetMap-7EBC6F?logo=openstreetmap&logoColor=white)
![Gemini](https://img.shields.io/badge/IA-Gemini-8E75B2?logo=googlegemini&logoColor=white)
![Estado](https://img.shields.io/badge/estado-prototipo-F08C28)

Proyecto II · Ingeniería Civil en Computación e Informática · Universidad de Tarapacá · Arica, 2026

</div>

---

## <img src="https://api.iconify.design/tabler/info-circle.svg?color=%230c2a5b" width="22" align="top"> Descripción

PathFinder es un dispositivo que se lleva puesto, compuesto por unas **gafas** con una cámara y una **pechera** que integra los sensores, el GPS y la unidad de procesamiento. La persona lo controla con la voz y recibe la información por audífonos y mediante vibraciones, con las manos libres para el bastón blanco, al que complementa y no reemplaza.

Las funciones críticas (detección de obstáculos, asistente de voz, ubicación y navegación) **funcionan sin internet**. Solo la descripción del entorno y la lectura de textos usan un servicio de inteligencia artificial en la nube.

## <img src="https://api.iconify.design/tabler/list-check.svg?color=%230c2a5b" width="22" align="top"> Funciones

| | Función | Descripción |
|:-:|---|---|
| <img src="https://api.iconify.design/tabler/radar-2.svg?color=%23f08c28" width="24"> | **Detección de obstáculos** | Dos sensores ultrasónicos “en V” miden la distancia; la pechera vibra del lado del obstáculo, con más intensidad a menor distancia (de 1,5 m a 30 cm). |
| <img src="https://api.iconify.design/tabler/microphone.svg?color=%23f08c28" width="24"> | **Asistente por voz** | Se activa con «Oye PathFinder». Reconocimiento de voz (Vosk) y síntesis de voz (Piper) sin conexión. |
| <img src="https://api.iconify.design/tabler/route.svg?color=%23f08c28" width="24"> | **Navegación guiada** | Mapa de Arica guardado en el dispositivo y rutas peatonales calculadas con A*, priorizando veredas y cruces seguros. Aviso 30 m antes de cada giro. |
| <img src="https://api.iconify.design/tabler/walk.svg?color=%23f08c28" width="24"> | **Navegación sin GPS** | Si no hay señal, guía por cuadras contando los pasos con el sensor de movimiento; el usuario confirma cada esquina diciendo «llegué». |
| <img src="https://api.iconify.design/tabler/map-pin.svg?color=%23f08c28" width="24"> | **Ubicación** | «¿Dónde estoy?» responde con la calle, el número aproximado y un lugar de referencia. |
| <img src="https://api.iconify.design/tabler/eye.svg?color=%23f08c28" width="24"> | **Describir y leer** | Con internet, describe lo que hay delante, lee letreros y vigila peligros en la ruta (Gemini). |
| <img src="https://api.iconify.design/tabler/alert-triangle.svg?color=%23f08c28" width="24"> | **Detección de caídas** | Ante un golpe seguido de quietud, pregunta si la persona está bien y, si no responde, pide ayuda en voz alta. |
| <img src="https://api.iconify.design/tabler/power.svg?color=%23f08c28" width="24"> | **Encendido con botón** | Un botón enciende el dispositivo y lo apaga de forma segura manteniéndolo 3 segundos. |

## <img src="https://api.iconify.design/tabler/sitemap.svg?color=%230c2a5b" width="22" align="top"> Arquitectura

El sistema se divide en dos capas: la **ESP32** reacciona de inmediato a los obstáculos sin depender de nada más, y la **Raspberry Pi 4** se encarga de la voz, la ubicación y la navegación.

```mermaid
flowchart LR
    subgraph ESP["ESP32 · capa de reacción"]
        US["2 sensores ultrasónicos"] --> E((Firmware))
        MPU["MPU-6050"] --> E
        E --> MOT["2 motores de vibración"]
    end
    subgraph RPI["Raspberry Pi 4 · capa de comprensión"]
        MIC["Micrófono"] --> VOSK["Vosk"]
        VOSK --> APP((PathFinderApp))
        GPS["GPS NEO-6M"] --> APP
        CAM["Cámara NoIR"] --> APP
        MAPA["Mapa de Arica + A*"] --> APP
        APP --> PIPER["Piper"] --> AUD["Audífonos"]
    end
    E <-->|"USB · JSON"| APP
    APP -.->|"solo con internet"| GEM["Gemini"]
```

## <img src="https://api.iconify.design/tabler/cpu.svg?color=%230c2a5b" width="22" align="top"> Hardware

| Componente | Uso |
|---|---|
| Raspberry Pi 4 | Unidad de procesamiento principal |
| ESP32 DevKit | Control de sensores y vibración en tiempo real |
| 2 sensores ultrasónicos Grove | Detección de obstáculos (izquierda y derecha) |
| MPU-6050 | Pasos, giros y caídas |
| GPS NEO-6M (vía GrovePi+) | Ubicación |
| Raspberry Pi Camera Module 2 NoIR | Descripción del entorno y lectura de textos |
| 2 motores de vibración + transistores 2N2222 | Alertas hápticas |
| Audífonos con micrófono | Comandos de voz y respuestas |
| Botón Grove | Encendido y apagado |
| Batería portátil 20.000 mAh | Alimentación |

**Conexiones de la ESP32**

| Pin | Conexión |
|---|---|
| G25 / G26 | MPU-6050 (SDA / SCL) |
| G27 | Sensor ultrasónico izquierdo (SIG) |
| G14 | Sensor ultrasónico derecho (SIG) |
| G32 / G33 | Motor izquierdo / derecho (base del 2N2222, con resistencia) |
| 3V3 / GND | Alimentación de los sensores |
| USB | Raspberry Pi (115.200 baudios) |

## <img src="https://api.iconify.design/tabler/folders.svg?color=%230c2a5b" width="22" align="top"> Estructura del repositorio

```
PathFinderApp/
├── Program.cs                 Punto de entrada: coordina voz, cámara, GPS, ESP32 y navegación
├── AudioAssistant.cs          Micrófono, palabra de activación y detección de comandos
├── VozPiper.cs                Síntesis de voz con prioridades
├── GeminiVisionService.cs     Descripción, lectura y preguntas sobre la imagen
├── CamaraFFmpeg.cs            Captura de la cámara (USB o CSI)
├── GpsService.cs              Lectura del GPS (gpsd)
├── EspLink.cs                 Comunicación con la ESP32 por USB
├── MapaLocal.cs               Carga del mapa de OpenStreetMap y grafo de calles
├── RuteadorLocal.cs           Cálculo de rutas con A* e indicaciones
├── BuscadorLocal.cs           Búsqueda de lugares, direcciones y esquinas
├── Navegador.cs               Guía paso a paso con GPS
├── NavegadorCuadras.cs        Guía por cuadras sin GPS
├── RutaPeatonal.cs            Modelo de ruta y servicio de rutas
├── PruebaMapa.cs              Modo de prueba del mapa por consola
├── instalar_pathfinder.sh     Instalador en la Raspberry Pi
├── ejecutar.sh                Inicia el programa con la configuración
├── actualizar_mapa.sh         Descarga y recorta el mapa de Arica
└── esp32/PathFinderESP32/     Firmware de la ESP32 (Arduino)
```

## <img src="https://api.iconify.design/tabler/download.svg?color=%230c2a5b" width="22" align="top"> Instalación

### Raspberry Pi

Requisitos: Raspberry Pi 4 con Raspberry Pi OS de 64 bits y el SDK de .NET 10.

```bash
# 1. Clonar el repositorio
git clone https://github.com/<usuario>/PathFinder-Proyecto2.git
cd PathFinder-Proyecto2

# 2. Compilar
dotnet publish -c Release -r linux-arm64 --self-contained -o ~/pathfinder

# 3. Instalar dependencias, modelos de voz y mapa, y configurar
cd ~/pathfinder
bash instalar_pathfinder.sh

# 4. Ejecutar
./ejecutar.sh
```

El instalador pide la clave de la API de Gemini, configura la cámara y el micrófono, descarga el modelo de voz en español y el mapa de Arica, y ofrece dejar PathFinder como servicio que inicia al encender.

### ESP32

Abrir `esp32/PathFinderESP32/PathFinderESP32.ino` en Arduino IDE (placa *ESP32 Dev Module*) y cargarlo, o con `arduino-cli`:

```bash
arduino-cli compile --fqbn esp32:esp32:esp32 esp32/PathFinderESP32
arduino-cli upload -p /dev/ttyUSB0 --fqbn esp32:esp32:esp32:UploadSpeed=115200 esp32/PathFinderESP32
```

## <img src="https://api.iconify.design/tabler/settings.svg?color=%230c2a5b" width="22" align="top"> Configuración

La configuración se guarda en `pathfinder.env`, junto al programa. **Este archivo contiene la clave de la API y no se sube al repositorio.**

| Variable | Descripción |
|---|---|
| `GEMINI_API_KEY` | Clave de la API de Gemini |
| `PATHFINDER_CSI` | `1` para usar la cámara de cinta (CSI) |
| `PATHFINDER_ROTACION` | Rotación de la cámara en grados (0, 90, 180, 270) |
| `PATHFINDER_NOIR` | `1` si la cámara es NoIR |
| `PATHFINDER_MIC` / `PATHFINDER_PARLANTE` | Dispositivos de audio (vacío = el del sistema) |
| `PATHFINDER_VOZ` | Voz de Piper |
| `PATHFINDER_BBOX` | Zona del mapa (por defecto, Arica) |
| `PATHFINDER_PASO_M` | Largo de paso en metros para la navegación sin GPS |
| `PATHFINDER_VIGILANCIA_SEG` | Cada cuántos segundos la cámara revisa peligros en la ruta |

## <img src="https://api.iconify.design/tabler/player-play.svg?color=%230c2a5b" width="22" align="top"> Uso

### Comandos de voz

Se dicen después de «Oye PathFinder».

| Comando | Acción |
|---|---|
| «¿Dónde estoy?» | Informa la ubicación |
| «Llévame a…» | Busca un destino y guía hasta él |
| «¿Cuánto falta?» / «Repite» | Distancia restante / repetir la indicación |
| «Llegué» | Confirma la esquina en la navegación sin GPS |
| «Otra ruta» / «Cancela la ruta» | Buscar otro camino / terminar la navegación |
| «Describe» / «Describe con detalle» | Describe lo que hay delante (internet) |
| «Lee» | Lee el texto que hay delante (internet) |
| «Estoy bien» | Responde después de una posible caída |
| «Gracias» | Termina la conversación |

### Vibraciones

| Patrón | Significado |
|---|---|
| Continua, de suave a fuerte | Obstáculo de ese lado, cada vez más cerca |
| Continua en ambos lados | Obstáculo al frente |
| Dos pulsos breves | Doblar hacia ese lado |
| Tres pulsos breves | Cruce adelante |
| Una vibración larga | Llegada al destino |
| Cinco pulsos muy cortos | Alerta: peligro o posible caída |

### Servicio

```bash
systemctl --user start pathfinder       # iniciar
systemctl --user stop pathfinder        # detener
journalctl --user -u pathfinder -f      # ver el registro
```

## <img src="https://api.iconify.design/tabler/users.svg?color=%230c2a5b" width="22" align="top"> Equipo

**Equipo 4-A** · Proyecto II · Profesor Diego Aracena Pizarro

- Maximiliano Burgos (jefe de proyecto)
- Germán Castro
- Martín Chávez
- Enzo Llancabure
- Martín Del Solar

---

<div align="center">

<sub>Datos del mapa © colaboradores de OpenStreetMap, bajo licencia ODbL.<br>
Proyecto académico de la Universidad de Tarapacá. PathFinder es un prototipo y complementa, no reemplaza, al bastón blanco.</sub>

</div>
