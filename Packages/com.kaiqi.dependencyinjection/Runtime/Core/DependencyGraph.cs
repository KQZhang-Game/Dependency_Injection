using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace DependencyInjection
{
    /// <summary>
    /// 依赖图：把 Scanner 的扫描结果整理成图，不做实例创建、不做成员注入、不碰注册表。
    ///
    /// 产物是只读数据：节点集合、出边/入度、每个节点的实例来源（E_NodeKind）、
    /// 创建所需的依赖参数、待注入成员。构建期校验也放在这里，因为校验只需要图信息。
    ///
    /// 每次 Build 都从头重建：过场景后 Bootstrap 会再次调用，旧数据必须丢弃，
    /// 否则注入成员列表会重复登记，同一个字段被赋两次、同一个方法被调两次。
    /// </summary>
    public class DependencyGraph
    {
        readonly Dictionary<Type, HashSet<Type>> outEdgeItems = new Dictionary<Type, HashSet<Type>>();
        readonly Dictionary<Type, int> inEdgeCounts = new Dictionary<Type, int>();

        // Unity 能力适配：场景对象判定、场景查找、日志
        readonly IDependencyRuntimeAdapter runtime;

        // 扫描数据来源。默认是 Scanner，测试可以替换成构造数据
        readonly IDependencyScanSource scanSource;

        // 类型 -> 标注的 [ServiceScope]。Build 不清空
        readonly Dictionary<Type, E_ServiceType> serviceTypeDict;

        // 节点 -> 实例来源。创建、注入、展示共用同一份判定，避免各写一套 if
        readonly Dictionary<Type, E_NodeKind> nodeKinds = new Dictionary<Type, E_NodeKind>();

        // 服务类型 -> 创建方式。Provider 与 Constructor 二选一，二者都没有的属于消费者（只注入、不创建）
        readonly Dictionary<Type, MethodInfo> provideMethods = new Dictionary<Type, MethodInfo>();
        readonly Dictionary<Type, ConstructorInfo> injectCtors = new Dictionary<Type, ConstructorInfo>();

        // 节点 -> 有序的依赖参数类型（构造参数 / provider 方法参数，保留顺序与重复，供实例化传参）
        readonly Dictionary<Type, List<Type>> dependencies = new Dictionary<Type, List<Type>>();

        // 宿主类型 -> 待注入成员。按宿主分组，因为注入的执行单位是「实例」；
        // 成员的依赖类型不额外记录，注入时从 FieldType / PropertyType / GetParameters() 现读。
        readonly Dictionary<Type, List<FieldInfo>> injectFields = new Dictionary<Type, List<FieldInfo>>();
        readonly Dictionary<Type, List<PropertyInfo>> injectProperties = new Dictionary<Type, List<PropertyInfo>>();
        readonly Dictionary<Type, List<MethodInfo>> injectMethods = new Dictionary<Type, List<MethodInfo>>();

        // 声明类型 -> 成员（含抽象类）。抽象类不是节点，但它的成员要合并给具体子类；
        // InjectExternal 也靠这份数据沿继承链注入。
        readonly Dictionary<Type, List<FieldInfo>> declaredInjectFields = new Dictionary<Type, List<FieldInfo>>();
        readonly Dictionary<Type, List<PropertyInfo>> declaredInjectProperties = new Dictionary<Type, List<PropertyInfo>>();
        readonly Dictionary<Type, List<MethodInfo>> declaredInjectMethods = new Dictionary<Type, List<MethodInfo>>();

        // 可能真正存在实例的类型，继承成员按它展开。抽象类只有是 MonoBehaviour 时才算，
        // 其余抽象类无法实例化，不给它们建节点。
        readonly HashSet<Type> hostCandidates = new HashSet<Type>();

        public DependencyGraph(IDependencyRuntimeAdapter runtime) : this(runtime, new ScannerScanSource())
        {
        }

        public DependencyGraph(IDependencyRuntimeAdapter runtime, IDependencyScanSource scanSource)
        {
            this.runtime = runtime;
            this.scanSource = scanSource;
            serviceTypeDict = scanSource.ServiceScopes;
        }

        /// <summary>重建整张图，并在构建期把确定的配置错误直接抛出来。</summary>
        public void Build()
        {
            outEdgeItems.Clear();
            inEdgeCounts.Clear();
            dependencies.Clear();
            provideMethods.Clear();
            injectCtors.Clear();
            injectFields.Clear();
            injectProperties.Clear();
            injectMethods.Clear();
            declaredInjectFields.Clear();
            declaredInjectProperties.Clear();
            declaredInjectMethods.Clear();
            hostCandidates.Clear();
            nodeKinds.Clear();

            ProvideDependencyEdges();
            ConstructDependencyEdges();
            ValidateAbstractCreators(); // 抽象类不能承载 [Provide] / [Inject] 构造函数
            CollectHostCandidates();    // 继承成员按候选宿主展开，先算出候选集
            FieldDependencyEdges();
            PropertyDependencyEdges();
            MethodDependencyEdges();
            BuildInEdgeCounts();
            ClassifyNodes();            // 判定每个节点的实例来源
            ValidateProviderHosts();    // 普通类宿主只能靠 [Inject] 构造函数拿依赖，否则一定是 null
            ValidateRootDependencies(); // Root 复用后仍持有旧依赖，所以不能依赖 Scene
        }

        /// <summary>
        /// 查作用域：节点自身优先（服务类型自己标了 [ServiceScope]），
        /// 查不到再回查声明类型（接口键 / 由工厂提供的服务，作用域写在实现类或工厂类上）。
        /// </summary>
        public E_ServiceType GetScope(Type node, Type declaringType)
        {
            if (serviceTypeDict.TryGetValue(node, out var scope)) return scope;
            if (serviceTypeDict.TryGetValue(declaringType, out scope)) return scope;
            throw new InvalidOperationException($"{node.FullName} 与其声明类型 {declaringType.FullName} 都没有 [ServiceScope]");
        }

        /// <summary>
        /// 收集 [Provide] 方法：节点 key 为方法返回类型，依赖为方法参数类型。
        /// 这样「provider 方法本身需要参数」的情况也会进入依赖图，不会被误判为零依赖。
        ///
        /// 同一返回类型只允许一个 Provider。谁生效取决于程序集加载顺序与 GetMethods 枚举顺序，
        /// 二者都不保证稳定；如果让后者静默覆盖前者，还会留下被覆盖方法的入边，
        /// 导致入度虚高甚至误报循环依赖。所以这里直接报错。
        /// </summary>
        private void ProvideDependencyEdges()
        {
            var methodsByService = new Dictionary<Type, List<MethodInfo>>();

            foreach (var method in scanSource.ProvideMethods)
            {
                var serviceType = method.ReturnType;
                if (serviceType == typeof(void)) continue;

                if (!methodsByService.TryGetValue(serviceType, out var methods))
                    methodsByService[serviceType] = methods = new List<MethodInfo>();
                methods.Add(method);
            }

            var conflicts = new List<string>();

            foreach (var entry in methodsByService)
            {
                if (entry.Value.Count > 1)
                {
                    conflicts.Add(
                        $"  {entry.Key.FullName} 存在多个 [Provide] 方法：\n"
                        + string.Join("\n", entry.Value.Select(m => $"    - {m.DeclaringType.FullName}.{m.Name}()")));
                    continue;   // 冲突类型不进图，避免留下不确定的边
                }

                var serviceType = entry.Key;
                var method = entry.Value[0];

                provideMethods[serviceType] = method;

                var parameterTypes = method.GetParameters().Select(p => p.ParameterType).ToList();
                dependencies[serviceType] = parameterTypes;

                foreach (var dependency in parameterTypes)
                {
                    if (!outEdgeItems.ContainsKey(dependency)) outEdgeItems[dependency] = new HashSet<Type>();
                    outEdgeItems[dependency].Add(serviceType);
                }
            }

            if (conflicts.Count > 0)
                throw new InvalidOperationException(
                    "以下服务类型存在多个 [Provide] 方法，无法确定使用哪一个：\n"
                    + string.Join("\n", conflicts)
                    + "\n请只保留一个；需要按平台或条件切换实现时，在同一个 [Provide] 内部判断返回。");
        }

        /// <summary>
        /// 收集 [Inject] 构造函数：节点 key 为实现类型，依赖为构造参数类型。
        ///
        /// 同一类型只允许一个 [Inject] 构造函数，理由与重复 [Provide] 相同：
        /// 多个重载无法决定用哪个，覆盖还会留下被覆盖重载的幽灵入边。
        ///
        /// 一个类型同时有 [Provide] 工厂和 [Inject] 构造函数也属于手误，没有正当用法：
        /// 有 [Inject] 构造函数就会被容器创建并按自身类型注册，[Provide] 因此是多余的。
        /// 这里先收集全部冲突再统一抛出，避免多个手误一次只能看到一个。
        /// </summary>
        private void ConstructDependencyEdges()
        {
            var conflicts = new List<string>();

            var ctorsByType = new Dictionary<Type, List<ConstructorInfo>>();
            foreach (var injectable in scanSource.InjectableConstructors)
            {
                var type = injectable.DeclaringType;
                if (!ctorsByType.TryGetValue(type, out var ctors))
                    ctorsByType[type] = ctors = new List<ConstructorInfo>();
                ctors.Add(injectable);
            }

            foreach (var entry in ctorsByType)
            {
                var injectableItemType = entry.Key;

                if (entry.Value.Count > 1)
                {
                    conflicts.Add(
                        $"  {injectableItemType.FullName} 存在多个 [Inject] 构造函数：\n"
                        + string.Join("\n", entry.Value.Select(c =>
                            $"    - ({string.Join(", ", c.GetParameters().Select(p => p.ParameterType.Name))})")));
                    continue;
                }

                var injectable = entry.Value[0];
                var parameterTypes = injectable.GetParameters().Select(p => p.ParameterType).ToList();

                if (provideMethods.TryGetValue(injectableItemType, out var provider))
                {
                    conflicts.Add(
                        $"  {injectableItemType.FullName} 同时声明了 [Inject] 构造函数和 [Provide] 工厂"
                        + $"（工厂在 {provider.DeclaringType.FullName}.{provider.Name}()）");
                    continue;
                }

                injectCtors[injectableItemType] = injectable;
                dependencies[injectableItemType] = parameterTypes;

                foreach (var type in parameterTypes)
                {
                    if (!outEdgeItems.ContainsKey(type)) outEdgeItems[type] = new HashSet<Type>();
                    outEdgeItems[type].Add(injectableItemType);
                }
            }

            // Provider 宿主先于它提供的服务创建：宿主走 Constructor 分支创建并注册，
            // 服务的创建才能复用到同一个宿主实例。
            // 只有声明了 [Inject] 构造函数的普通类宿主需要这条边：无构造注入的宿主没有依赖，创建顺序无关。
            foreach (var entry in provideMethods)
            {
                var hostType = entry.Value.DeclaringType;
                if (runtime.IsSceneBehaviour(hostType)) continue;
                if (!injectCtors.ContainsKey(hostType)) continue;

                if (!outEdgeItems.ContainsKey(hostType)) outEdgeItems[hostType] = new HashSet<Type>();
                outEdgeItems[hostType].Add(entry.Key);
            }

            if (conflicts.Count > 0)
                throw new InvalidOperationException(
                    "以下类型的创建方式不唯一，无法确定使用哪一个：\n"
                    + string.Join("\n", conflicts)
                    + "\n每种类型只能有一个来源：删掉多余的 [Provide]，或删掉多余的 [Inject] 构造函数。");
        }

        /// <summary>
        /// 抽象类不能作为创建方式的声明者：既不能被容器实例化，也不能作为场景宿主被查找
        /// （场景里可能有多个子类实例，无法确定用哪一个）。
        /// 这类配置必然是手误，构建期直接报错，不能让它从扫描结果里静默消失。
        /// </summary>
        private void ValidateAbstractCreators()
        {
            var problems = new List<string>();

            foreach (var entry in provideMethods)
            {
                var hostType = entry.Value.DeclaringType;
                if (!hostType.IsAbstract) continue;
                problems.Add(
                    $"  {hostType.FullName}.{entry.Value.Name}() 声明了 [Provide]（服务 {entry.Key.FullName}）");
            }

            foreach (var type in injectCtors.Keys)
            {
                if (!type.IsAbstract) continue;
                problems.Add($"  {type.FullName} 的构造函数声明了 [Inject]");
            }

            if (problems.Count == 0) return;

            throw new InvalidOperationException(
                "以下创建方式声明在抽象类上，抽象类无法实例化：\n"
                + string.Join("\n", problems)
                + "\n请把 [Provide] / [Inject] 构造函数移到具体类；抽象基类只应承载 [Inject] 成员。");
        }

        private void FieldDependencyEdges()
        {
            foreach (var group in GroupByDeclaringType(scanSource.InjectableFields, field => field.DeclaringType))
            {
                declaredInjectFields[group.Key] = group.Value;
                AddMemberEdges(
                    group.Key,
                    group.Value,
                    (field, host) => AddOutEdge(field.FieldType, host),
                    injectFields);
            }
        }

        private void PropertyDependencyEdges()
        {
            foreach (var group in GroupByDeclaringType(scanSource.InjectableProperties, property => property.DeclaringType))
            {
                declaredInjectProperties[group.Key] = group.Value;
                AddMemberEdges(
                    group.Key,
                    group.Value,
                    (property, host) => AddOutEdge(property.PropertyType, host),
                    injectProperties);
            }
        }

        private void MethodDependencyEdges()
        {
            foreach (var group in GroupByDeclaringType(scanSource.InjectableMethods, method => method.DeclaringType))
            {
                declaredInjectMethods[group.Key] = group.Value;
                AddMemberEdges(
                    group.Key,
                    group.Value,
                    (method, host) =>
                    {
                        foreach (var parameter in method.GetParameters())
                            AddOutEdge(parameter.ParameterType, host);
                    },
                    injectMethods);
            }
        }

        private static Dictionary<Type, List<TMember>> GroupByDeclaringType<TMember>(
            IEnumerable<TMember> members,
            Func<TMember, Type> declaringTypeOf)
        {
            var grouped = new Dictionary<Type, List<TMember>>();
            foreach (var member in members)
            {
                var declaringType = declaringTypeOf(member);
                if (!grouped.TryGetValue(declaringType, out var list))
                    grouped[declaringType] = list = new List<TMember>();
                list.Add(member);
            }
            return grouped;
        }

        /// <summary>
        /// 收集可能真正存在实例的类型：容器会创建的类型（构造函数注入、服务返回类型、Provider 宿主），
        /// 以及声明了注入成员的类型。继承成员只展开到这些类型上，避免为不可能存在的实例建节点。
        /// </summary>
        private void CollectHostCandidates()
        {
            hostCandidates.Clear();

            foreach (var type in injectCtors.Keys) AddHostCandidate(type);
            foreach (var serviceType in provideMethods.Keys) AddHostCandidate(serviceType);
            foreach (var method in provideMethods.Values) AddHostCandidate(method.DeclaringType);
            foreach (var field in scanSource.InjectableFields) AddHostCandidate(field.DeclaringType);
            foreach (var property in scanSource.InjectableProperties) AddHostCandidate(property.DeclaringType);
            foreach (var method in scanSource.InjectableMethods) AddHostCandidate(method.DeclaringType);
        }

        private void AddHostCandidate(Type type)
        {
            if (type == null || !type.IsClass) return;

            // 抽象类只有在场景里才可能有实例（FindObjectsByType 会连带子类），
            // 其余抽象类无法实例化，不能作为宿主节点
            if (type.IsAbstract && !runtime.IsSceneBehaviour(type)) return;

            hostCandidates.Add(type);
        }

        /// <summary>
        /// 把一个声明类型上的成员登记到它应该注入的宿主节点。
        ///
        /// 场景类型（MonoBehaviour，含抽象基类）：声明类型本身就是节点，
        /// 场景查找会连带子类实例，因此只登记在声明类型上，子类节点不再重复登记。
        ///
        /// 非场景类型：声明类型及其所有具体子类都可能有实例。抽象类自己不能实例化，
        /// 成员只合并给具体子类；具体基类保留自身节点，同时也合并给子类。
        /// </summary>
        private void AddMemberEdges<TMember>(
            Type declaringType,
            List<TMember> members,
            Action<TMember, Type> addDependencyEdges,
            Dictionary<Type, List<TMember>> target)
        {
            foreach (var host in GetMemberHosts(declaringType))
            {
                if (!target.TryGetValue(host, out var list))
                    target[host] = list = new List<TMember>();
                list.AddRange(members);

                foreach (var member in members)
                    addDependencyEdges(member, host);
            }
        }

        private IEnumerable<Type> GetMemberHosts(Type declaringType)
        {
            if (runtime.IsSceneBehaviour(declaringType))
            {
                yield return declaringType;
                yield break;
            }

            foreach (var host in hostCandidates)
                if (declaringType.IsAssignableFrom(host))
                    yield return host;
        }

        private void AddOutEdge(Type dependency, Type consumer)
        {
            if (!outEdgeItems.ContainsKey(dependency)) outEdgeItems[dependency] = new HashSet<Type>();
            outEdgeItems[dependency].Add(consumer);
        }

        /// <summary>
        /// 根据出边表重建入度表。这样做保证三件事：
        /// 1. 所有节点都进入入度表：只被依赖、自身没有依赖的服务（如 ServiceA/ServiceB）
        ///    会得到入度 0，拓扑排序才能找到起点；
        /// 2. 入度只统计去重后的边，避免同一依赖被字段/属性/方法/构造重复引用时
        ///    计数偏大，导致节点永远不会变成 0（被误判成循环依赖）；
        /// 3. 入度表与出边表始终一致，不需要在每个扫描方法里手工维护。
        /// </summary>
        private void BuildInEdgeCounts()
        {
            inEdgeCounts.Clear();

            // 节点全集 = 出边表两端 ∪ provider 返回类型 ∪ 构造注入类型。
            // 后两者即便没有任何边，也必须作为零入度节点存在，否则拓扑排序会漏掉它们。
            var allNodes = new HashSet<Type>();
            foreach (var kv in outEdgeItems)
            {
                allNodes.Add(kv.Key);
                allNodes.UnionWith(kv.Value);
            }
            allNodes.UnionWith(provideMethods.Keys);
            allNodes.UnionWith(injectCtors.Keys);
            // 注入宿主的声明类型也必须进节点集。只带零参数 [Inject] 方法的宿主没有任何边，
            // 不并进来就会在注入阶段被整个跳过。
            allNodes.UnionWith(injectFields.Keys);
            allNodes.UnionWith(injectProperties.Keys);
            allNodes.UnionWith(injectMethods.Keys);

            foreach (var node in allNodes)
                inEdgeCounts[node] = 0;

            // 再按去重后的出边累加入度
            foreach (var kv in outEdgeItems)
                foreach (var consumer in kv.Value)
                    inEdgeCounts[consumer] = inEdgeCounts[consumer] + 1;
        }

        /// <summary>
        /// 给每个节点判定实例来源。
        /// Unregistered 不创建也不注入：从类型上无法区分「漏注册的服务」和「外部创建的对象」，
        /// 自动创建会把前者悄悄换成新实例，所以这里只告警，由业务方显式处理。
        /// </summary>
        private void ClassifyNodes()
        {
            var externalHosts = new List<Type>();

            foreach (var node in inEdgeCounts.Keys)
            {
                var kind = Classify(node);
                nodeKinds[node] = kind;

                if (kind == E_NodeKind.Unregistered && IsInjectionHost(node) && !HasHostedDescendant(node))
                    externalHosts.Add(node);
            }

            if (externalHosts.Count > 0)
                runtime.LogWarning(
                    "以下类型有 [Inject] 成员，但既无 [Provide]、无 [Inject] 构造函数、也不是 MonoBehaviour，"
                    + "容器不会创建也不会注入它们：\n  "
                    + string.Join("\n  ", externalHosts.Select(t => t.FullName))
                    + "\n若它们是服务，请补 [Provide]；若是外部创建的对象，请在创建后调用 injector.InjectExternal(instance)。");
        }

        private E_NodeKind Classify(Type node)
        {
            if (provideMethods.ContainsKey(node)) return E_NodeKind.Provider;
            if (injectCtors.ContainsKey(node)) return E_NodeKind.Constructor;
            if (runtime.IsSceneBehaviour(node)) return E_NodeKind.SceneBehaviour;
            return E_NodeKind.Unregistered;
        }

        /// <summary>该节点是否有需要注入的成员，用来区分「注入宿主」和「纯依赖类型」。</summary>
        private bool IsInjectionHost(Type node) =>
            injectFields.ContainsKey(node) || injectProperties.ContainsKey(node) || injectMethods.ContainsKey(node);

        /// <summary>
        /// 该类型是否有子类会成为宿主。有的话它的成员已经合并给子类，
        /// 再提示「容器不会注入它」会误导，问题应该指向真正没有来源的子类。
        /// </summary>
        private bool HasHostedDescendant(Type type)
        {
            foreach (var host in hostCandidates)
                if (host != type && type.IsAssignableFrom(host))
                    return true;
            return false;
        }

        /// <summary>
        /// 普通类 Provider 宿主若没有 [Inject] 构造函数，容器只能 Activator 无参创建，它不会进入注入流程；
        /// 而 [Provide] 方法在服务创建阶段执行，成员注入要等到全部服务注册之后，
        /// 所以宿主上的 [Inject] 字段/属性/方法在工厂执行时必然是 null。这是确定的配置错误，直接抛。
        /// </summary>
        private void ValidateProviderHosts()
        {
            var invalid = provideMethods.Values
                .Select(method => method.DeclaringType)
                .Distinct()
                .Where(hostType =>
                    !runtime.IsSceneBehaviour(hostType)
                    && !injectCtors.ContainsKey(hostType)
                    && IsInjectionHost(hostType))
                .ToList();

            if (invalid.Count > 0)
                throw new InvalidOperationException(
                    "以下 [Provide] 宿主不是 MonoBehaviour，也没有 [Inject] 构造函数，却声明了 [Inject] 成员：\n  "
                    + string.Join("\n  ", invalid.Select(t => t.FullName))
                    + "\n[Provide] 方法在服务创建阶段执行，成员注入要等到全部服务注册之后，此时宿主上的依赖一定是 null。"
                    + "\n请给宿主声明 [Inject] 构造函数，或把宿主改成 MonoBehaviour。");
        }

        /// <summary>查询节点作用域，查不到返回 false。用于校验，不抛异常。</summary>
        private bool TryGetScope(Type node, out E_ServiceType scope)
        {
            if (serviceTypeDict.TryGetValue(node, out scope)) return true;
            var declaringType = provideMethods.TryGetValue(node, out var method) ? method.DeclaringType : node;
            return serviceTypeDict.TryGetValue(declaringType, out scope);
        }

        /// <summary>
        /// Root 级服务跨场景复用，但 Scene 级服务会在过场景时被销毁重建。
        /// Root 若依赖 Scene，复用时持有的是已废弃的旧实例，问题只在运行时才暴露，所以构建期就拦掉。
        /// </summary>
        private void ValidateRootDependencies()
        {
            var invalid = new List<string>();

            foreach (var node in inEdgeCounts.Keys)
            {
                if (!TryGetScope(node, out var scope) || scope != E_ServiceType.Root) continue;
                if (!dependencies.TryGetValue(node, out var deps)) continue;

                foreach (var dependency in deps)
                {
                    if (TryGetScope(dependency, out var dependencyScope) && dependencyScope == E_ServiceType.Scene)
                        invalid.Add($"{node.FullName}（Root）依赖了 {dependency.FullName}（Scene）");
                }
            }

            if (invalid.Count > 0)
                throw new InvalidOperationException(
                    "Root 级服务不能依赖 Scene 级服务：Root 跨场景复用，Scene 依赖会在过场景时被销毁重建。\n  "
                    + string.Join("\n  ", invalid)
                    + "\n请把依赖方也改成 Scene，或把被依赖的服务改成 Root。");
        }

        public IReadOnlyDictionary<Type, HashSet<Type>> OutEdges => outEdgeItems;
        public IReadOnlyDictionary<Type, int> InEdgeCounts => inEdgeCounts;
        public IReadOnlyDictionary<Type, MethodInfo> ProvideMethods => provideMethods;
        public IReadOnlyDictionary<Type, ConstructorInfo> InjectConstructors => injectCtors;
        public IReadOnlyDictionary<Type, List<Type>> Dependencies => dependencies;
        public IReadOnlyDictionary<Type, List<FieldInfo>> InjectFields => injectFields;
        public IReadOnlyDictionary<Type, List<PropertyInfo>> InjectProperties => injectProperties;
        public IReadOnlyDictionary<Type, List<MethodInfo>> InjectMethods => injectMethods;
        public IReadOnlyDictionary<Type, E_NodeKind> NodeKinds => nodeKinds;
        public IEnumerable<Type> Nodes => inEdgeCounts.Keys;

        /// <summary>
        /// 取声明在指定类型上的注入成员（不含继承）。InjectExternal 沿继承链逐层调用它，
        /// 让基类（含抽象基类）上的注入点在容器外手工创建的对象上也能生效。
        /// </summary>
        public bool TryGetDeclaredMembers(
            Type type,
            out List<FieldInfo> fields,
            out List<PropertyInfo> properties,
            out List<MethodInfo> methods)
        {
            var hasFields = declaredInjectFields.TryGetValue(type, out fields);
            var hasProperties = declaredInjectProperties.TryGetValue(type, out properties);
            var hasMethods = declaredInjectMethods.TryGetValue(type, out methods);
            return hasFields || hasProperties || hasMethods;
        }

        public string DescribeGraph()
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("节点与创建方式:");
            foreach (var node in inEdgeCounts.Keys)
            {
                var kind = nodeKinds[node];
                var deps = dependencies.TryGetValue(node, out var list)
                    ? string.Join(", ", list.Select(t => t.Name))
                    : "-";
                sb.AppendLine($"  {node.Name} [{kind}] 入度={inEdgeCounts[node]} 依赖=[{deps}]");
            }
            sb.AppendLine("outEdgeItems (被依赖类型 -> 依赖它的类型):");
            foreach (var kv in outEdgeItems)
                sb.AppendLine($"  {kv.Key.Name} -> [{string.Join(", ", kv.Value.Select(t => t.Name))}]");
            sb.AppendLine("inEdgeCounts (节点 -> 依赖数量):");
            foreach (var kv in inEdgeCounts)
                sb.AppendLine($"  {kv.Key.Name} : {kv.Value}");
            return sb.ToString();
        }
    }
}
