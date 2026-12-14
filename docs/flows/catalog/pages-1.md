# Страницы Blazor · Часть 1

[Карта](../INDEX.md) · [В браузере](../index.html#catalog/pages) · QwenShoggoth `main`

Маршруты @page. Ниже перечислены явные зависимости @inject в файле страницы. Вложенные компоненты могут запрашивать другие службы.

## `/`

`Workspace.razor` · `src/Shoggoth.Host/Components/Pages/Workspace.razor:1`

```
ProjectRegistry
LiveHub
DetachedProcessManager
SlotManager
ConfigPaths
DiskFileBrowser
MultimodalOptions
IJSRuntime
IServiceProvider
NavigationManager
```


## `/agents`

`Agents.razor` · `src/Shoggoth.Host/Components/Pages/Agents.razor:1`

```
ProjectRegistry
LiveHub
DetachedProcessManager
SlotManager
ConfigPaths
MultimodalOptions
IJSRuntime
```


## `/agents/{AgentId}/chat`

`AgentChat.razor` · `src/Shoggoth.Host/Components/Pages/AgentChat.razor:1`

```
ProjectRegistry
LiveHub
DetachedProcessManager
SlotManager
IJSRuntime
MultimodalOptions
```


## `/builds`

`Builds.razor` · `src/Shoggoth.Host/Components/Pages/Builds.razor:1`

```
RebuildService
```


## `/dashboard`

`Dashboard.razor` · `src/Shoggoth.Host/Components/Pages/Dashboard.razor:1`

```
ProjectRegistry
SlotManager
IServiceProvider
```


## `/diagnostics`

`Diagnostics.razor` · `src/Shoggoth.Host/Components/Pages/Diagnostics.razor:1`

```
ConfigPaths
SlotManager
ProjectRegistry
IGitService
```


## `/events`

`EventsLog.razor` · `src/Shoggoth.Host/Components/Pages/EventsLog.razor:1`

```
ProjectRegistry
```


## `/kanban`

`Kanban.razor` · `src/Shoggoth.Host/Components/Pages/Kanban.razor:1`

```
ProjectRegistry
LiveHub
```


## `/processes`

`Processes.razor` · `src/Shoggoth.Host/Components/Pages/Processes.razor:1`

```
ProjectRegistry
DetachedProcessManager
```


## `/repos`

`ReposState.razor` · `src/Shoggoth.Host/Components/Pages/ReposState.razor:1`

```
ProjectRegistry
IGitService
```


## `/search`

`Search.razor` · `src/Shoggoth.Host/Components/Pages/Search.razor:1`

```
ProjectRegistry
```


## `/settings`

`Settings.razor` · `src/Shoggoth.Host/Components/Pages/Settings.razor:1`

```
ConfigPaths
SlotManager
ProjectRegistry
ToolLimitsOptions
BackgroundJobOptions
IJSRuntime
HostRuntimeOptions
McpServerManager
```


## `/tasks/{TaskId}`

`TaskDetails.razor` · `src/Shoggoth.Host/Components/Pages/TaskDetails.razor:1`

```
ProjectRegistry
IGitService
LiveHub
NavigationManager
```


## `/tools`

`Tools.razor` · `src/Shoggoth.Host/Components/Pages/Tools.razor:1`

```
ProjectRegistry
ConfigPaths
```


## `/workspace`

`Workspace.razor` · `src/Shoggoth.Host/Components/Pages/Workspace.razor:2`

```
ProjectRegistry
LiveHub
DetachedProcessManager
SlotManager
ConfigPaths
DiskFileBrowser
MultimodalOptions
IJSRuntime
IServiceProvider
NavigationManager
```
