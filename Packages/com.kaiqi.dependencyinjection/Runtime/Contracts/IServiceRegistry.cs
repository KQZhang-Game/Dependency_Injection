using System;

namespace DependencyInjection
{
    public interface IServiceRegistry
    {
        void ClearAllSceneService();
        void Register(Type type, object instance, E_ServiceType serviceType);
        /// <summary>移除单个服务。装配失败回滚时使用，避免半初始化的实例留在表里被后续轮次复用。</summary>
        void Unregister(Type type, E_ServiceType serviceType);
        bool TryGetValue(Type type, out object instance);
    }
}
