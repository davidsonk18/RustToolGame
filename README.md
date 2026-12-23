<div align="center">
  <img src="Assets/App.png" alt="Rust Toolkit icon" width="96">

  <h1>Rust Toolkit</h1>

  <p><strong>Rendimiento, diagnóstico y ahorro energético para jugadores de Rust.</strong></p>

  <p>Herramienta comunitaria de código abierto para Windows.</p>

  <p><a href="https://github.com/davidsonk18/RustToolGame/releases">Descargar la versión experimental</a> · <a href="https://github.com/davidsonk18/RustToolGame/issues">Reportar un problema</a></p>
</div>

## ¿Para qué sirve?

Rust Toolkit centraliza la monitorización del hardware, las recomendaciones de configuración de Rust, el cambio temporal de resolución y la gestión del consumo energético del equipo. El objetivo es ayudar a identificar cuellos de botella y comparar ajustes de rendimiento con mediciones reales.

La aplicación es independiente de Facepunch y funciona a través de servicios documentados de Windows. Las opciones de Rust se aplican manualmente en el juego. La versión 0.1.0 es una alfa comunitaria.

## Características

| Módulo | Función |
| --- | --- |
| Resumen | CPU, RAM del sistema, GPU, memoria gráfica y RAM residente/privada del propio Toolkit. |
| GPU | Detección de adaptadores NVIDIA, AMD e Intel mediante DXGI, carga y memoria mediante contadores WDDM de Windows. Selección de GPU en equipos híbridos. |
| Rendimiento | Perfiles orientativos y copia de comandos documentados de Rust para establecer límites FPS, consultar estadísticas y ejecutar el benchmark de juego. |
| Resolución | Modos disponibles para la pantalla principal, frecuencia de actualización y prueba reversible con 15 segundos de confirmación. |
| Energía | Selección de planes existentes de Windows, recuperación del plan anterior, prevención opcional de suspensión automática y solicitud de apagado/encendido de pantalla. |
| Avisos | Alarma local por intervalo y acceso a Rust+ para configurar Smart Alarm en el juego. |
| Diagnóstico | Grabación y exportación local de métricas CSV para comparar sesiones de forma reproducible. |

### Compatibilidad gráfica

| Métrica | NVIDIA | AMD | Intel |
| --- | --- | --- | --- |
| Detección de adaptador | DXGI | DXGI | DXGI |
| Utilización por motor | WDDM | WDDM | WDDM |
| Memoria dedicada y compartida | WDDM | WDDM | WDDM |
| Temperatura y potencia | NVIDIA SMI, si están disponibles | Pendiente | Pendiente |

Los controladores deben exponer sus contadores WDDM. Los valores de sensores ausentes se muestran con un guion. La ruta WDDM se verificó en un equipo NVIDIA; se necesitan pruebas en hardware AMD e Intel. La utilización corresponde al motor gráfico más ocupado, agregando los procesos por motor y sin sumar motores independientes como si fueran un único porcentaje.

## Cómo instalar y usar

1. Descarga el ejecutable x64 de la [release más reciente](https://github.com/davidsonk18/RustToolGame/releases).
2. Abre Rust Toolkit. La distribución autónoma incluye el runtime de .NET, por lo que no requiere instalar Python ni .NET aparte.
3. Consulta el resumen del equipo. Si dispones de varios adaptadores, selecciona el que quieras observar.
4. Usa **Rendimiento** para copiar manualmente ajustes de FPS o iniciar el benchmark oficial dentro de Rust.
5. En **Resolución**, selecciona un modo compatible y prueba el cambio. Confírmalo antes de que expire el temporizador para conservarlo durante la sesión.
6. En **Energía y AFK**, elige un plan energético y las opciones de pantalla, suspensión y aviso. Finaliza el modo para restaurar el estado previo.
7. En **Diagnóstico**, inicia una grabación y expórtala a CSV para comparar sesiones.

Los valores RAM del pie de la aplicación representan la memoria residente en RAM y los bytes privados asignados al propio proceso. Las páginas secundarias se crean al abrirlas por primera vez. La captura reduce su frecuencia durante AFK y se detiene al minimizar la ventana cuando no hay una sesión AFK o grabación activa; en ese caso se liberan los recursos de los contadores gráficos. La potencia de GPU, si está disponible, se integra por muestreo para estimar el consumo de esa GPU; para todo el PC hace falta un medidor externo.

## Seguridad y privacidad

El Toolkit lee métricas del sistema, admite cambios reversibles de Windows y proporciona instrucciones manuales de configuración. Evita la automatización del juego, la inyección de código, la lectura/escritura de su memoria y los cambios de sus archivos. Respeta las normas de [Facepunch](https://facepunch.com/legal/tos/), las [directrices de modding](https://facepunch.com/legal/modding) y las reglas de cada servidor.

Las métricas se procesan localmente. Los CSV se guardan por elección del usuario y no incluyen rutas privadas, cuentas ni identificadores del adaptador. Los archivos de recuperación están en los datos locales del Toolkit. Los binarios, las credenciales y las métricas del usuario están excluidos del repositorio.

Los avisos de ataques mediante Smart Alarm se configuran con [Rust+](https://rust.facepunch.com/news/companion-app-update). Las alertas telefónicas y las mediciones automáticas de FPS aún están pendientes.

## Compilar desde el código fuente

Requisitos: Windows compatible con .NET 10 y SDK de .NET 10.

```powershell
git clone https://github.com/davidsonk18/RustToolGame.git
cd RustToolGame
dotnet build -c Release
dotnet run
```

Generar el ejecutable autónomo x64:

```powershell
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
```

## Colaborar

Los forks y pull requests son bienvenidos. Para reportar un error, indica la versión de Windows, el fabricante/modelo de GPU, la versión del Toolkit y los pasos para reproducirlo. Elimina datos personales antes de adjuntar registros.

Los cambios que modifiquen ajustes de Windows deben incluir comprobación del resultado, recuperación del estado previo y manejo de errores. Los cambios relacionados con el juego deben seguir las reglas oficiales.

## English

Rust Toolkit is an unofficial, open-source Windows utility for Rust players. It collects system and GPU telemetry, offers reversible display and Windows power settings, provides manual guidance for documented game settings, and exports local CSV diagnostics.

NVIDIA, AMD and Intel adapter detection uses DXGI and WDDM performance counters. NVIDIA temperature and power are available when its command-line sensor provider is installed. AMD/Intel sensor support and real-hardware validation are planned. Download the standalone x64 executable from [Releases](https://github.com/davidsonk18/RustToolGame/releases) or build using the .NET 10 SDK as described above. Forks, issues and pull requests are welcome.

## Licencia

[MIT](LICENSE). Rust es propiedad de Facepunch Studios. Rust Toolkit es una aplicación comunitaria no oficial.
