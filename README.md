# CodexChatSync

[English](README.md) | **Español**

Sincroniza, exporta e importa **chats de Codex Desktop** entre equipos, usando un repositorio privado de GitHub o paquetes ZIP portables. Funciona como un flujo `git status / push / pull`, solo para chats.

Construido con **.NET 10** y **Avalonia UI 12.2.2**, para Windows y Linux.

## Características

- Aplicación de escritorio (Avalonia) y herramienta de línea de comandos (`codex-sync`).
- Sincronización por la API REST de GitHub. No necesita tener Git instalado.
- Traslado sin conexión con paquetes `.zip` verificados con SHA-256.
- Estados: Sincronizado, Solo local, Local más reciente, Solo remoto, Remoto más reciente, Divergencia.
- Filtros por ID de chat o proyecto.
- Remapeo de rutas entre equipos y sistemas operativos (`cwd`, `runtime_workspace_roots`).
- Backup automático antes de cada importación.

## Qué se sincroniza

| Origen en `~/.codex` | Contenido | Al importar |
|---|---|---|
| `sessions/` | Archivos rollout `.jsonl` (agrupa chats de varios segmentos) | Agrega o actualiza archivos |
| `session_index.jsonl` | Índice de sesiones | Se actualiza |
| `state_5.sqlite` | Tabla `threads` | Upsert dinámico; conserva los valores `creator_*` del destino y resuelve `project_id` |
| `sqlite/codex.db` | `local_thread_catalog`, `catalog_revision` | Se actualiza |

Nunca se leen `auth.json` ni los archivos de secretos.

> [!WARNING]
> **Esta herramienta no depura ni cifra el contenido de los chats.** Cualquier contraseña, token, cadena de conexión o código privado pegado en un chat se sube con él (gzip comprime, no cifra). Usa un repositorio **privado** al que solo tú tengas acceso.

## Modelo de seguridad

- **Fusión aditiva:** sincronizar nunca elimina chats locales ni remotos.
- La lectura local es de solo lectura.
- Para importar, **Codex Desktop debe estar cerrado**.
- Antes de escribir se crea un backup en `~/.codex/sync-backups/<timestamp>/`.
- Un chat local más reciente no se sobrescribe, salvo que uses `--overwrite` (CLI).
- Un chat remoto más reciente **sí** actualiza la copia local al hacer pull o importar.
- Push fusiona el `manifest.json` remoto y parte del árbol del último commit, así que conserva los chats subidos desde otros equipos.

### Restaurar un backup

La restauración devuelve `session_index.jsonl`, `state_5.sqlite` y `sqlite/codex.db` al estado guardado. **No** borra los `.jsonl` de `sessions/`. Los chats creados o importados después de ese backup pueden dejar de verse en Codex, aunque sus archivos sigan en disco.

## Requisitos

- SDK de .NET 10
- Datos de Codex Desktop en `~/.codex`
- Para GitHub: un repositorio privado y un token de acceso personal *fine-grained* limitado a ese repositorio, con permiso **Contents: Read and write**

## Compilar y ejecutar

```bash
dotnet build CodexChatSync.slnx -c Release
dotnet test CodexChatSync.slnx -c Release

# Aplicación de escritorio
dotnet run --project src/CodexChatSync.App

# CLI
dotnet run --project src/CodexChatSync.Cli -- doctor
```

## Inicio rápido

**1. Revisar el almacén local**

```bash
codex-sync doctor
codex-sync list
```

**2. Configurar GitHub**

```bash
codex-sync config github --owner <usuario> --repo <repo> --token <pat> --test
```

Un token escrito en la línea de comandos puede quedar en el historial de la terminal. Como alternativa, usa la variable de entorno `CODEX_SYNC_GITHUB_TOKEN` o la ventana de configuración de GitHub.

**3. Subir desde el equipo A**

```bash
codex-sync status
codex-sync push
```

**4. Descargar en el equipo B**

Configura los mapeos de rutas si cambian el usuario o las carpetas, **cierra Codex Desktop** y ejecuta:

```bash
codex-sync pull
```

## Comandos

| Comando | Función |
|---|---|
| `doctor` | Revisa el almacén de Codex y los procesos activos |
| `list` | Lista los chats locales |
| `config` | Configura la herramienta |
| `map` | Administra los mapeos de rutas |
| `status` | Compara local y remoto |
| `push` / `pull` | Sube a / descarga de GitHub |
| `export` / `import` | Crea / importa paquetes ZIP |
| `backups` / `restore` | Lista / restaura backups |

## Mapeo de rutas

| Origen | Destino |
|---|---|
| `C:\Users\ana\Documents` | `C:\Users\luis\Documents` |
| `C:\Users\ana\Documents` | `/home/ana/Documents` |

Al mapear a una ruta POSIX se elimina el prefijo `\\?\` y los separadores pasan a `/`. La comparación de rutas distingue mayúsculas en Linux y no en Windows.

## Configuración y almacenamiento del token

| SO | Archivo de configuración | Protección |
|---|---|---|
| Windows | `%APPDATA%\CodexChatSync\config.json` | Token cifrado con DPAPI |
| Linux | `~/.config/CodexChatSync/config.json` | Permisos `0600` (solo propietario) |

## Estructura del proyecto

```text
CodexChatSync.slnx
Directory.Build.props
src/
  CodexChatSync.Core/   # Lectura/escritura, transportes, diff, secretos
  CodexChatSync.Cli/    # codex-sync
  CodexChatSync.App/    # Aplicación de escritorio Avalonia
tests/
  CodexChatSync.Tests/  # Parser, rutas, diff, round-trip ZIP, GitHub simulado, DPAPI
```

| Componente del núcleo | Responsabilidad |
|---|---|
| `CodexStoreReader` | Lectura de chats, títulos, proyectos y fechas |
| `CodexStoreWriter` | Importación segura con backup |
| `RolloutPathRemapper` | Reescritura de rutas |
| `GitHubApiTransport` | Commits atómicos, `.jsonl.gz`, subida incremental |
| `ZipBundleTransport` | Exportación e importación ZIP |
| `SyncDiffEngine` / `SyncOrchestrator` | Estados y flujo de sincronización |
| `SecretProtector` / `ConfigStore` | Protección del token y configuración |

## Estado del proyecto

Última ejecución registrada: compilación Release con 0 advertencias y 0 errores, 12/12 pruebas superadas y una comprobación de solo lectura contra un almacén real de Codex en Windows (hecha antes de migrar a Avalonia).

**Aún sin verificar:**

- Push/pull contra un repositorio real de GitHub
- Una importación real en `~/.codex`
- El uso interactivo de la interfaz Avalonia
- La ejecución en Linux

## Limitaciones

- Solo chats: no sincroniza configuración, credenciales ni código de los proyectos.
- Las eliminaciones no se propagan.
- Depende del formato interno de Codex Desktop, que una actualización puede cambiar.
- El historial del repositorio crece cada vez que se vuelven a subir chats actualizados.
