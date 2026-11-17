# Changelog

## [Unreleased]
### Added
- 基类（含抽象基类）上的 `[Inject]` 字段 / 属性 / 方法支持继承注入，不再被静默跳过
- `InjectExternal` 沿继承链注入，基类上的注入点对容器外创建的对象生效

### Changed
- `[Provide]` 与 `[Inject]` 构造函数声明在抽象类上改为构建期报错

## [0.1.0] - 2026-11-01
### Added
- 特性驱动装配（`[Provide]` / `[Inject]` / `[ServiceScope]`）
- Kahn 拓扑排序建图、反拓扑序销毁、构建期环检测
- `Scene` / `Root` 双作用域，Root 跨场景复用
- `IServiceReady` 就绪回调、`IDisposableService` 销毁契约
- 构建期校验（宿主缺少构造注入、工厂与构造函数冲突、Root 依赖 Scene、缺少 `[ServiceScope]`）
- 纯 C# 的 `Runtime` 程序集（`noEngineReferences: true`）与 Unity 适配层分离
