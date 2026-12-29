# WinBoost — instrucciones para el agente (Codex)

Optimizador de PC comercial para Windows 10/11. Diferencial: transparencia (undo por tweak,
metricas verificables, tweaks documentados, sin placebos). Responder en español latinoamericano,
directo y tecnicamente preciso. Si algo no se pudo verificar, decirlo; no inventar rutas, nombres
ni valores.

## Como se trabaja
- Los cambios llegan como prompts numerados (`NN_nombre.txt`), pegados en el chat. Ejecutar solo lo
  que pide el prompt; respetar su seccion FUERA DE ALCANCE y no hacer "arreglos de paso".
- La fuente de verdad es el archivo real. Si un nombre, conteo o Id del prompt no coincide con el
  codigo: PARAR y reportar la diferencia antes de editar.
- Bugs: leer, diagnosticar y reportar la causa raiz antes de corregir. No parchear a ciegas.
- Las preguntas de producto (seccion PREGUNTAS de un prompt) se relevan y reportan, no se resuelven.
- Guardar los cambios directo en los archivos. No imprimir archivos completos en el chat.
- Al terminar, reportar breve: que cambio y donde, que se verifico y con que resultado, y que quedo
  sin verificar.

## Limites
- Repo PUBLICO. Nunca agregar claves, tokens, generador de licencias ni binarios. En CHANGELOG y
  docs, los temas de licencias y seguridad se redactan neutros: que se hizo, nunca el mecanismo de
  una debilidad.
- No leer ni buscar fuera de la carpeta del repo, salvo pedido explicito.
- No ejecutar WinBoost ni aplicar o revertir tweaks en esta maquina: la app corre elevada y modifica
  el sistema real. La validacion visual y funcional la hace Tomy.
- No publicar (`Publish-CSharp.ps1`), no hacer `git push`, tags ni releases salvo pedido explicito.
- Commits solo cuando el prompt los pide, con `git add <ruta>` explicito; nunca `git add -A` ni
  `git add .`. Nunca `reset --hard`, `clean`, `stash`, `rebase`, `--amend` ni descartar cambios sin
  commitear que no hizo esta sesion.
- No agregar paquetes NuGet ni otras dependencias sin aprobacion.
- `TweakStateStore`: el valor original se captura solo al aplicar un tweak, nunca durante el barrido
  de estado. El guard `if (!HasEntry(id))` no se toca.

## Edicion de archivos en Windows
- Conservar la codificacion (UTF-8, con o sin BOM segun el archivo) y los fines de linea existentes.
- No reescribir archivos con `Set-Content`, `Out-File` o `>` de Windows PowerShell 5.1: su
  codificacion por defecto rompe acentos. Usar la herramienta de edicion del agente.
- Despues de editar, revisar `git diff --stat`: si un archivo aparece cambiado entero, se rompio la
  codificacion o los fines de linea; corregirlo antes de seguir.

## Archivos del proyecto
- `AGENTS.md` — fuente unica de instrucciones para agentes. `CLAUDE.md` solo la importa.
- `src-csharp/` — proyecto C#/.NET 8 WPF, unica version oficial y distribuida (ver
  "Convenciones C#" abajo)
- `src-csharp/WinBoost/Services/` — logica sin UI (namespace `WinBoost.Services`); las ventanas y dialogos viven un nivel arriba
- `version.json` — check de updates en GitHub
- `Create-Icon.ps1` — genera `WinBoost.ico` (usado por el instalador y el `.csproj` C#)
- `Gen-License.ps1` — emision de licencias (uso interno, NO trackeado en git)
- `docs/PENDIENTES.md` — features pendientes con checkboxes
- `docs/CHANGELOG.md` — historial completo de implementaciones
- `docs/ARQUITECTURA_TWEAKS.md` — inventario y arquitectura del registro de tweaks (la seccion 7 es el estado real de hoy)
- `legacy/` — version PowerShell descontinuada (jubilada en el corte 6.3). Sin soporte,
  no se desarrolla mas. Ver `legacy/README.md`. No tocar salvo pedido explicito del usuario.

## Stack
- C# / .NET 8, WPF
- Libreria de UI de terceros: **WPF-UI** `4.3.0` (paquete NuGet `WPF-UI`, unico del proyecto)
- Nombre de la app: **WinBoost**

## Migracion a C# / WPF — COMPLETA (corte 6.3)
La migracion de PowerShell 5.1 a C#/WPF esta cerrada. El proyecto en `src-csharp/` es la
UNICA version oficial: el instalador, el auto-updater y el release de GitHub apuntan solo
a ella. El `.ps1` original (`OptimizarPC_App.ps1` + `OptimizarPC_UI.xaml`) fue jubilado a
`legacy/`. El XAML activo es `src-csharp/WinBoost/MainWindow.xaml` — ya NO se comparte con
el XAML legacy (`legacy/OptimizarPC_UI.xaml`), que quedo congelado y diverge del actual.

## Convenciones C# (src-csharp)
- .NET 8, WPF. Nullable habilitado.
- async/await + Task.Run para TODO trabajo pesado; nunca bloquear el hilo UI.
- Actualizar la UI desde background via Dispatcher.
- Los elementos con x:Name en el XAML son campos tipados generados; NO usar FindName
  manual.
- Brushes y colores desde recursos XAML tipados.
- P/Invoke nativo en una clase NativeMethods dedicada.
- Registrar cada cambio de codigo (feature, fix o mantenimiento) en `docs/CHANGELOG.md`: entrada
  nueva arriba de todo, con titulo `## <que se hizo> (<archivo del prompt>)`. Las entradas viejas no
  se reescriben. Cambios solo de docs: titulo `## Documentación: ...`. Un corte de solo lectura no
  lleva entrada.
- Validacion funcional de un release candidate: SIEMPRE sobre el .exe generado por
  `src-csharp/Publish-CSharp.ps1` (self-contained single-file), NUNCA solo sobre
  `dotnet build` ni `dotnet run`. `dotnet build` sirve para validar que compila
  (sintaxis) durante el desarrollo; NO sustituye la validacion funcional sobre el
  publicado. Motivo: el single-file/self-contained cambia la carga de assemblies,
  la resolucion de rutas y la extraccion a disco respecto del Debug — hay bugs que
  solo existen en ese modo (ej. el FileNotFoundException de
  System.Text.RegularExpressions por cache de extraccion parcial, ver CHANGELOG.md).

## Codigo legacy (`legacy/`)
Congelado, sin soporte. Contiene una clave publica RSA VIEJA y rotada (ver
`docs/CHANGELOG.md`) — nunca redistribuir ni reactivar. Las reglas de
PowerShell 5.1/XAML con las que se desarrollo (operadores prohibidos, patron `Get-Ctrl`/
`Flush-UI`, etc.) quedan documentadas en el historial de `docs/CHANGELOG.md`, no aca; no
aplican a desarrollo activo. Si alguna vez hace falta tocar ese codigo (deberia ser
excepcional y a pedido explicito), revisar ese historial antes de editar.

## Estilo visual
- Fondo `#0D0D0D` | Cards `#161616` | Acento `#00C8FF`
- Tipografia Segoe UI | CornerRadius 6-8
- Colores de estado: ok `#22C55E` | warn `#F59E0B` | err `#EF4444` | info `#00C8FF`
- Estilos de boton: `BtnMain` / `BtnSec` / `BtnPreset` / `BtnDanger` / `BtnNav` / `BtnNavActive` / `BtnNavLicense` / `BtnNavIcon` / `BtnNavIconActive` / `BtnGlossyCyan` / `BtnGlossyDark` / `BtnToggleOn` / `BtnToggleOff` (+ `CardGlossy` para cards)

## Orden de tabs (SelectedIndex / SetActiveNav en MainWindow.xaml.cs)
Corte 27: Consola dejo de ser tab (overlay). Corte 30: Info del sistema dejo de ser tab; **Home**
paso a ser la ENTRADA de la app. Corte 56: Tuning Avanzado dejo de ser tab (sus 3 controles
migraron a Tweaks); Tweaks/Network/Limpieza corrieron un indice hacia abajo. Corte 66: el tab
**Optimizar clasico** (el original, indice 0) se retiro completo — era la pantalla mas antigua y
con mas superficie de toda la app, con sus 26/26 tweaks + Limpieza ya migrados a Tweaks/Network/
Limpieza desde los cortes anteriores (ver `docs/ARQUITECTURA_TWEAKS.md` 7.2). TODOS los indices
restantes corrieron un lugar hacia abajo; Home arranca ahora en `SetActiveNav(1)`.

Agrupacion real del sidebar (corte 78): **Home** suelto arriba de todo, grupo **PRINCIPAL** (Tweaks,
Network, Limpieza, Bloatware) y grupo **SISTEMA** (Herramientas, Arranque, Historial); Consola,
Ajustes y Licencia en la fila de iconos del fondo. El indice del tab NO sigue ese orden visual.
- 0 = Herramientas
- 1 = **Home** (dashboard de entrada; ex Info del sistema). Item `navHome`, arriba de todo del sidebar.
- 2 = Arranque
- 3 = Bloatware
- 4 = Historial
- 5 = Ajustes
- 6 = Licencia
- 7 = **Tweaks** (corte 38, piloto Fase A; Scheduler CPU/HAGS/Politica termica sumados en el corte
  56, ex tab Tuning Avanzado). Item `navTweaks`, primero del grupo **PRINCIPAL** del sidebar (corte
  78). Cards generadas en codigo desde `App.Tweaks.All` (`TweakRegistry`), NO en
  XAML a mano. Universo completo de 27 tweaks (24 acá + 3 en Network) — ver
  `docs/ARQUITECTURA_TWEAKS.md`.
- 8 = **Network** (corte 47, Fase C Paso 1; DNS + DNSFlush sumados en el Paso 2, corte 48). Item
  `navNetwork`, en **PRINCIPAL** debajo de Tweaks. Misma mecanica que
  Tweaks: cards generadas en codigo (`LoadNetworkTabAsync`, `MainWindow.xaml.cs`) desde
  `App.Tweaks.All` filtrado a `Categoria == TweakCategoria.Red` — comparten el mismo
  `_tweakCardRefs`/`BuildTweakCard`/`UpdateTweakCardUi` que Tweaks (`LoadTweaksTabAsync` excluye esa
  categoria). Nagle y TCP viven ahi (mudados desde Tweaks, misma definicion/Id, sin cambio de
  logica) junto con DisableIPv6. DNS (selector de 4 proveedores + revert real por-adaptador,
  `DnsPresetService.cs`) y DNSFlush (primer caso de `QuickActionRegistry.cs`, acciones de un solo
  click sin estado) no salen de `BuildTweakCard` — ninguno de los dos encaja en el molde
  `TweakDefinition`: la card de DNS esta escrita a mano en el XAML del tab, y la de DNSFlush la
  genera `BuildQuickActionCard`.
- 9 = **Limpieza** (corte 49, Fase C Paso 3). Item `navLimpieza`, en **PRINCIPAL** debajo de Network.
  TRES bloques (corte 75): limpieza de archivos, Mantenimiento automatico y Limpieza del Driver
  Store — los dos ultimos mudados desde Herramientas. El primero es una card hecha a mano
  (`LoadLimpiezaTabAsync`/`RunLimpiezaAsync`, `MainWindow.xaml.cs`) con los 8 items de limpieza de
  `OptimizationService.CleanupTweaks` (subido a `internal` para reusarlo) +
  `ConfirmOptimizationDialog` (hoy su unico caller) antes de ejecutar. Sin revert (borrar
  temporales/cache/logs no es reversible) y sin TweakStateStore de por medio.
- Consola: ya NO es tab. Overlay modal (`consoleOverlay`) via `OpenConsoleOverlay()` (icono `navConsola`,
  badge de errores, o automatico al correr TRIM/Desfrag o bloatware).
- Info del sistema: ya NO es tab. Hardware + componentes -> overlay `systemInfoOverlay`
  (`OpenSystemInfoOverlay()`, boton "System Info" del Home). El monitor en vivo alimenta los medidores
  circulares del Home; el score alimenta la malla de salud del Home.
- Tuning Avanzado: ya NO es tab (corte 56). Scheduler de CPU (Win32PrioritySeparation), HAGS y
  Politica termica migraron a la seccion **Tweaks** (categoria `Rendimiento` desde el corte 102), con revert
  real via `TweakStateStore` en vez del viejo mecanismo que llamaba `BackupService` directo.
- **Optimizar (clasico): ya NO es tab (corte 66).** Retirado completo: pantalla y code-behind
  exclusivo eliminados. `OptimizationService.RunAsync`/`GetPreset` **NO se tocaron** — siguen
  intactos como motor exclusivo del modo `-Silent` de CLI (`App.RunSilentAsync`, `App.xaml.cs`),
  que ya llamaba a esos dos directo sin pasar por la pantalla ni por ningun metodo de
  `MainWindow.xaml.cs`. Rastros vivos del retiro: `btnExportHTML` (Consola) quedo oculto
  (`Visibility="Collapsed"`) por falta de fuente de datos, `btnHomeOptimize` navega a Tweaks, y
  el `OnboardingDialog` quedo en 3 pasos (se le saco el paso de seleccion de perfil).

## Modulos implementados
Ver `docs/PENDIENTES.md` (modulos 1-3: rediseño UX/UI, nuevas funcionalidades y obligatorio para
salir al mercado) y `docs/CHANGELOG.md` para el detalle de cada implementacion.

## Arranque de sesion
1. `git status --short`: si hay cambios sin commitear que el prompt no menciona, avisar antes de editar.
2. Leer la parte de `docs/PENDIENTES.md` que toque la tarea.
3. `docs/CHANGELOG.md` pesa mas de 500 KB: NO leerlo entero. Leer las entradas mas recientes (estan
   arriba) y buscar por numero de corte, Id o nombre de archivo.
4. Si no se pidio una tarea concreta, proponer el primer item sin tilde `[ ]` de PENDIENTES.md y
   esperar confirmacion.

## Verificar
- `dotnet build src-csharp\WinBoost\WinBoost.csproj` con 0 errores y 0 warnings, despues de todo
  cambio de codigo o XAML. Si falla porque `WinBoost.exe` esta en uso, pedirle a Tomy que cierre la
  app; no matar el proceso.
- Si el sandbox bloquea la restauracion de NuGet, pedir aprobacion para ese comando; no cambiar
  versiones ni fuentes de paquetes para esquivarlo.
- La validacion funcional la hace Tomy sobre el .exe publicado (ver "Convenciones C#"). No declarar
  validado visualmente algo que solo compilo.
