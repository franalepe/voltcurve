# VoltCurve

Undervolt automático para tarjetas NVIDIA RTX en Windows, pensado para que cualquier persona pueda bajar temperaturas y consumo sin editar la curva de voltaje a mano.

Estado: fork en desarrollo. La base es RTX Auto Curve Optimizer de Steffen Mohring, licencia MIT. La interfaz, el asistente y la recuperación se están adaptando para VoltCurve.

## Qué hace la base

- Lee la curva de voltaje y frecuencia de la tarjeta.
- Mide el rendimiento de fábrica y busca el voltaje mínimo estable.
- Verifica cada prueba con un test de estrés que detecta errores de cálculo, no solo caídas de FPS.
- Genera propuestas de rendimiento, eficiencia y consumo.
- Registra cada intento y recupera el estado si el PC se cuelga.
- Puede guardar el resultado en un perfil de MSI Afterburner.

## Requisitos

- Windows 10 (1809 o posterior) o Windows 11, 64 bits.
- NVIDIA RTX 20, 30, 40 o 50 de escritorio. Las laptops pueden tener la curva bloqueada por el fabricante.
- .NET 10 SDK solo para compilar. El ejecutable publicado no necesita el SDK.
- Permisos de administrador para escribir la curva.

## Compilar

```powershell
C:\Users\Frank\.dotnet\dotnet.exe build .\VoltCurve.slnx -c Release
```

El ejecutable de la interfaz queda en `src\VoltCurve.App\bin\x64\Release\net10.0-windows10.0.26100.0\win-x64\`. La herramienta de línea de comandos queda en `src\VoltCurve.Cli\bin\Release\net10.0-windows\`.

## Seguridad

El undervolt no sube el voltaje, pero un perfil inestable puede hacer que el driver se reinicie o que el PC se congele. Guardá tu trabajo antes de probar. Usá los perfiles con margen y validalos en tus juegos antes de dejarlos fijos.

## Licencia

MIT. Ver `LICENSE` y `NOTICE.md`.
