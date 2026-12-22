# VoltCurve

Optimizador automático de undervolt para tarjetas gráficas **NVIDIA** en Windows 10/11, con perfiles propios, persistencia al iniciar sesión sin depender de MSI Afterburner y un overlay compacto de rendimiento.

> Base: fork de *RTX Auto Curve Optimizer* (Steffen Mohring, licencia MIT). Ver `LICENSE` y `NOTICE.md`.

## Qué incluye

- **Optimización automática de curva V/F:** mide el rendimiento de fábrica y busca el reloj máximo estable por voltaje usando una prueba de estrés DirectX 12 que detecta errores de cálculo en milisegundos.
- **Perfiles propios y cambio en 1 clic:** pestaña **Perfiles** para alternar entre curvas guardadas, volver a **Fábrica (Stock)** y ver el **Plan activo** desde **Resumen**.
- **Persistencia nativa al inicio de Windows:** guarda tu curva y crea una tarea programada con privilegios elevados (`VoltCurve Apply Profile`) para reaplicarla al iniciar sesión **sin usar MSI Afterburner**.
- **Overlay estilo NVIDIA (`Ctrl+Shift+O`):** tarjeta flotante compacta (*click-through*) con **FPS reales** (ETW pasivo de Windows, sin inyectar DLLs y compatible con anti-cheats), temperatura (`°C`), consumo (`W`), uso de CPU (`%`), reloj (`MHz`) y voltaje (`mV`), más icono en la bandeja del sistema.
- **Registro de artefactos y recuperación ante cuelgues:** botón *"Vi un problema"* durante las pruebas para excluir voltajes inestables y restauración automática de offsets si ocurre un reinicio o cuelgue.
- **Interfaz bilingüe:** Español e Inglés (configurable en **Ajustes**).

## Compatibilidad

- **Sistema operativo:** Windows 10 (1809 o posterior) o Windows 11 de 64 bits.
- **GPU soportada:** **Solo NVIDIA** (arquitecturas RTX con control de curva V/F vía NVAPI/NVML; probado en RTX 2060 de escritorio y RTX 5050 Laptop).
  - **No compatible con AMD ni Intel Arc** (usa APIs nativas exclusivas de NVIDIA).
  - En algunas laptops el fabricante puede bloquear la edición de la curva V/F desde el BIOS/driver.
- **Permisos:** requiere ejecutarse como **Administrador** para modificar la curva en el driver y capturar FPS por ETW.

## Cómo descargar e instalar

En la sección [**Releases**](https://github.com/franalepe/voltcurve/releases) tienes dos formatos (ninguno requiere instalar .NET):

### Opción 1: Instalador (recomendado)
1. Descarga **`VoltCurve-Setup-v0.2.1.exe`** (o la versión más reciente en Releases).
2. Ejecútalo, elige si quieres crear el icono en el Escritorio y completa la instalación.
3. Abre **VoltCurve** (acepta el permiso de Administrador cuando Windows lo solicite).

### Opción 2: Versión portable (sin instalar)
1. Descarga **`VoltCurve-win-x64.zip`**.
2. Extrae la carpeta **`VoltCurve`** en una ruta fija (por ejemplo `C:\Apps\VoltCurve\`).
3. Ejecuta **`VoltCurve.App.exe`** como **Administrador**.

En ambos casos, dentro de **Ajustes → Overlay de rendimiento (FPS)** o con **`Ctrl+Shift+O`** puedes activar/ocultar el contador en juegos en modo *Sin bordes* o *Ventana*.

## Compilar desde el código fuente

Requiere **.NET 10 SDK** en Windows x64:

```powershell
dotnet build .\VoltCurve.slnx -c Release
dotnet test .\VoltCurve.slnx -c Release --filter "Category!=Gpu"
```

El binario autocontenido queda en `src\VoltCurve.App\bin\x64\Release\net10.0-windows10.0.26100.0\win-x64\`.

## Advertencia de seguridad

El undervolt no incrementa el voltaje de la GPU, pero una frecuencia demasiado alta para un voltaje bajo puede provocar reinicios del controlador o congelamientos temporales. Guarda tu trabajo antes de ejecutar pruebas de estrés y valida cada perfil en tus juegos antes de dejarlo fijo al inicio. Úsalo bajo tu propia responsabilidad.

## Licencia

MIT. Ver `LICENSE` y `NOTICE.md`.
