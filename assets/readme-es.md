---

🌐  [English](../README.md) | Español

---

<img width="550" height="667" alt="RAID-Util demo" src="../docs/media/raid-util.gif" />

---

# RAID‑Util

[![Release](https://img.shields.io/github/v/release/mijocecr/raid-util?label=release)](https://github.com/mijocecr/raid-util/releases/latest)
[![AUR](https://img.shields.io/aur/version/raid-util-bin?label=AUR)](https://aur.archlinux.org/packages/raid-util-bin)
[![CI](https://github.com/mijocecr/raid-util/actions/workflows/ci.yml/badge.svg)](https://github.com/mijocecr/raid-util/actions/workflows/ci.yml)
[![License](https://img.shields.io/github/license/mijocecr/raid-util)](../LICENSE.txt)

RAID -> (Redundant Array of Independent Disks)

RAID‑Util es una aplicación gráfica diseñada para simplificar la gestión,
supervisión y mantenimiento de arreglos RAID por software en Linux (`mdadm`).
Ofrece una interfaz limpia y moderna que permite a los administradores trabajar
con arreglos RAID, grupos JBOD y discos individuales sin depender de comandos
complejos de terminal.

El objetivo del proyecto es ofrecer una utilidad **segura, intuitiva y fiable**
adecuada para homelabs, servidores y usuarios de escritorio avanzados que quieren
control total sobre su almacenamiento sin arriesgar la integridad del sistema.

---

## Manuales

- [User manual (English, PDF)](../docs/RAID-Util-Manual-EN.pdf)
- [Manual de uso (Español, PDF)](../docs/RAID-Util-Manual.pdf)

---

## Propósito

Gestionar arreglos RAID con `mdadm` puede ser muy potente, pero también
propenso a errores, especialmente cuando se trabaja con varios discos, arreglos
degradados, limpieza de metadatos u operaciones a nivel de sistema. RAID‑Util
presenta estas capacidades mediante una interfaz estructurada que pone el
énfasis en la **claridad, la seguridad y la coherencia**, ayudando a evitar
errores destructivos y a agilizar el flujo de trabajo.

---

## Funcionalidades principales

### Gestión de arreglos RAID
- Crear, ensamblar, detener y eliminar arreglos RAID
- Compatibilidad con niveles RAID: **0, 1, 4, 5, 6, 10, Linear, JBOD**
- Añadir, retirar, reincorporar y reparar discos
- Iniciar resincronización, reshape y comprobaciones de coherencia
- Supervisión en tiempo real del estado, progreso y eventos del arreglo
- Detectar arreglos detenidos a partir de los metadatos de `mdadm` y mostrar sus
  discos miembro
- Advertir antes de ensamblar si un arreglo detenido ha perdido discos miembro
- Manejo seguro de arreglos degradados o en recuperación

### Gestión de discos
- Ver todos los discos agrupados por arreglo
- Inicializar, limpiar o borrar metadatos RAID
- Consultar datos SMART (temperatura, estado, atributos)
- Detectar discos del sistema y protegerlos de acciones destructivas

### Integración con el sistema
- Detección universal de la ruta de `mdadm`
- Todas las operaciones se ejecutan mediante helpers controlados con `sudo`
- Comprobaciones del sistema previas a la interfaz para garantizar un arranque
  seguro
- Actualización automática de `mdadm.conf` cuando cambian los arreglos
- Regeneración opcional de initramfs cuando es necesario

### Interfaz moderna
- Construida con Avalonia para una experiencia coherente entre plataformas
- Diseño limpio y organizado con pestañas dedicadas: **Status**, **Arrays RAID**,
  **Disks**, **Logs**
- Indicadores de progreso en tiempo real para las operaciones RAID
- Tema de iconos HDD unificado para todos los tipos de disco
- Diseñada para la legibilidad y la seguridad operativa

---

## Instalación

Los paquetes precompilados y las compilaciones AppImage están disponibles en la
página de GitHub del proyecto:

**https://github.com/mijocecr/raid-util/releases**

RAID‑Util está disponible en el Arch User Repository.

Instalar con yay:

```bash
yay -S raid-util-bin
```

Instalar con paru:

```bash
paru -S raid-util-bin
```

Clonado manual de AUR:

```bash
git clone https://aur.archlinux.org/raid-util-bin.git
cd raid-util-bin
makepkg -si
```

---

## Ejecutar RAID‑Util

### Desde el código fuente:

```bash
git clone https://github.com/mijocecr/raid-util.git
cd raid-util
dotnet run
```

### Interfaz de línea de comandos

Cuando no se detecta una sesión gráfica, RAID‑Util inicia un **menú numerado**
en la terminal. El mismo menú puede forzarse en cualquier momento:

```bash
dotnet run -- --cli    # forzar la CLI
dotnet run -- --gui    # forzar la GUI
dotnet run -- --help   # mostrar los argumentos disponibles
```

Cada opción se elige por número, incluidas las confirmaciones (`1) Yes`,
`2) No`), por lo que no hay que memorizar la sintaxis de `mdadm`. La CLI y la
GUI llaman a los mismos servicios, lo que garantiza idénticos puntos de montaje,
permisos y códigos de salida.

Los privilegios se obtienen sin bloquear: primero se prueba `sudo -n`, la
contraseña se pide una sola vez cuando hace falta y todas las llamadas
posteriores permanecen no interactivas. `doas` es compatible con reglas
`NOPASSWD`; se evita deliberadamente el prompt interactivo de `doas` porque
bloquearía la interfaz.

### Prueba de humo (sin discos reales)

```bash
./scripts/smoke-cli.sh
```

Compila el proyecto y ejecuta los menús y el flujo de limpieza profunda contra
herramientas falsas en un `PATH` temporal. No se toca ningún dispositivo ni se
necesita contraseña de sudo.

---

## Requisitos

Para funcionar correctamente, RAID‑Util necesita:

- Un sistema Linux con `mdadm` instalado  
- `systemd` para gestionar los servicios relacionados con RAID  
- `smartmontools` para la supervisión SMART de discos  
- Privilegios administrativos para operaciones como crear arreglos, limpiar
  metadatos o gestionar discos  
- Acceso a `/etc/mdadm/mdadm.conf` o `/etc/mdadm.conf` según la distribución

---

## Resumen de uso

RAID‑Util se organiza en varias secciones, cada una centrada en un aspecto
concreto de la gestión RAID y de discos:

- **Status** — Revisa información del sistema, estado del servicio RAID y salud
  general.
- **Arrays RAID** — Crea, ensambla, detiene, elimina y repara arreglos RAID.
- **Disks** — Inspecciona discos, consulta datos SMART, borra metadatos RAID,
  monta/desmonta particiones y expulsa dispositivos USB de forma segura.
- **Logs** — Inspecciona mensajes del sistema y eventos RAID en tiempo real.

Cada sección está diseñada con etiquetas claras, diseños estructurados y
mensajes informativos para guiar al usuario en flujos seguros y predecibles.

---

## Contribuir

Se agradecen contribuciones, sugerencias e informes de incidencias. Usa el
rastreador de incidencias de GitHub o envía un pull request para participar en
el desarrollo del proyecto.

---

## Licencia

RAID‑Util se distribuye bajo la **Licencia MIT**, que permite el uso,
modificación y distribución libres.

---

## Estado del proyecto

RAID‑Util es estable, seguro y adecuado para uso en producción en servidores
domésticos, homelabs y entornos de pequeñas oficinas. Se centra en la fiabilidad
y no modifica ninguna configuración RAID fuera de las acciones explícitas del
usuario.

---

<img width="1264" height="842" alt="RAID-Util interface" src="../docs/media/raid-util-poster.png" />

---
