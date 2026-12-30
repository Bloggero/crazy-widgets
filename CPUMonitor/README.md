# CPU & Hardware Monitor para Windows

Widget de escritorio ultra-ligero y moderno para Windows desarrollado en C# + WPF + .NET.

---

## Características

- **Monitor de CPU en Tiempo Real:** Porcentaje de uso global.
- **Monitor de Temperatura Multi-Fuente:**
  - Soporta Intel (Core / Package / Core Max) y AMD Ryzen (Tctl / Tdie / CCD).
  - Compatible con Windows 10 (versión 2004/build 19041 o posterior) y Windows 11.
  - Selector de compatibilidad de temperatura en **Configuración → Temperatura del CPU** (Automático, Windows 10, Windows 11).
  - Sensores directos del CPU mediante LibreHardwareMonitor; el sensor de socket y las zonas térmicas de Windows se usan como alternativas identificadas con `~`.
  - La temperatura de GPU se obtiene por separado y nunca se muestra como temperatura del CPU.
  - Colores dinámicos según el umbral térmico (Normal, >70°C Templado, >85°C Alerta).
- **Monitor de RAM:** Porcentaje de uso y memoria exacta en GB utilizados / totales.
- **Monitor de Red y Disco:** Descarga/Subida en tiempo real y porcentaje de actividad del disco.
- **Rendimiento Asíncrono:** La lectura de hardware se realiza en segundo plano sin congelar ni ralentizar el hilo de la interfaz gráfica.
- **Diseño Moderno & Temas:** Soporte para modo Oscuro Minimalista y tema SpeedRunners.
- **Ventana Flotante:** Sin bordes, arrastrable, transparencia configurable y modo Siempre Encima (`Topmost`).
- **Atajo Global Configurable:** Ocultar o mostrar rápidamente el widget (por defecto `Ctrl + Shift + M`).
- **Inicio Automático con Windows:** Configuración con privilegios elevados vía Programador de Tareas o Registro de Windows.
- **100% Nativo:** Sin Electron, sin consumo excesivo de RAM y sin requerir conexión a Internet.

---

## Compilación y Empaquetado Optimizado

Se incluye el script interactivo `build_all.bat` para compilar con un solo clic.

### Modos de compilación disponibles:

1. **Versión Ligera (Framework-Dependent Single-File, ~2 - 4 MB):**
   ```powershell
   dotnet publish CPUMonitor.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:SatelliteResourceLanguages="en-US;es" -o publish
   ```

2. **Versión Standalone (Self-Contained Single-File Comprimido, ~45 - 55 MB):**
   ```powershell
   dotnet publish CPUMonitor.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:SatelliteResourceLanguages="en-US;es" -o publish
   ```

El ejecutable optimizado se generará en:
```text
publish\CPUMonitor.exe
```

---

## Permisos de Administrador, PawnIO y Sensores

- `LibreHardwareMonitorLib` 0.9.6 utiliza el controlador firmado **PawnIO** (en lugar del antiguo `WinRing0`, bloqueado por Windows Defender en Windows 10 y 11) para leer los registros MSR del CPU (Intel `IA32_THERM_STATUS` / `IA32_PACKAGE_THERM_STATUS` y AMD `Tctl`/`Tdie`/`SMU`).
- **Sin PawnIO instalado**, `LibreHardwareMonitor` no devuelve sensores internos del CPU y Windows recurre a zonas térmicas ACPI/WMI del firmware, que en muchos equipos (por ejemplo laptops Dell) devuelven un valor fijo como `~25 °C`.
- Si **PawnIO** no está instalado, CPUMonitor lo detecta automáticamente y ofrece descargarlo e instalarlo desde el instalador oficial firmado (`PawnIO_setup.exe`, verificando su firma digital Authenticode) al iniciar o desde **Configuración → Temperatura del CPU**. También puedes colocar `PawnIO_setup.exe` junto a `CPUMonitor.exe` para instalación sin conexión.
- El archivo `app.manifest` ya solicita elevación automática (`requireAdministrator`).
- No es necesario desactivar las protecciones de Windows ni Memory Integrity (HVCI) para usar el widget.

## Seleccionar la lectura de temperatura

| Perfil | Orden si no hay sensor directo del CPU ni del socket |
| --- | --- |
| Automático (predeterminado) | Detecta Windows 11 a partir del build 22000; en los builds anteriores utiliza Windows 10. |
| Windows 10 | ACPI `MSAcpi_ThermalZoneTemperature`, después `Win32_PerfFormattedData_Counters_ThermalZoneInformation`. |
| Windows 11 | Contador `Win32_PerfFormattedData_Counters_ThermalZoneInformation`, después ACPI `MSAcpi_ThermalZoneTemperature`. |

La selección se guarda con las demás opciones y se aplica en la siguiente actualización sin reiniciar el widget. Ambos perfiles prueban el otro proveedor si el primero no devuelve un valor válido o falla. Las consultas WMI se limitan a una cada dos segundos por perfil, incluso si no hay sensores disponibles.

El símbolo `~` identifica una lectura de socket o zona térmica (aproximación, no temperatura interna del procesador). Si ningún proveedor ofrece un valor válido, se muestra `--°C`. El detalle del CPU indica la fuente y el perfil utilizados. Windows no expone una temperatura interna del CPU universal para todos los equipos; un sensor ausente o bloqueado puede hacer que no esté disponible en ambos perfiles.

## Validación

Con .NET 8 SDK instalado, desde la carpeta `CPUMonitor`:

```powershell
dotnet build CPUMonitor.csproj -c Release
dotnet run --project tests/CPUMonitor.Tests.csproj -c Release
```

Las pruebas verifican selección automática/manual, persistencia y compatibilidad de configuraciones anteriores, orden y fallback de proveedores, conversión de unidades, descarte de zonas no válidas y caché sin valores obsoletos. Para validar sensores reales, abrir el widget elevado en Windows 10 y Windows 11, guardar cada perfil y comprobar la actualización, fuente y persistencia tras reiniciar. Comparar una lectura directa del CPU con la de un monitor de hardware de confianza; las lecturas `~` pueden diferir porque no representan necesariamente el mismo sensor.
