using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;

namespace OnlyWinget.Controls;

/// <summary>Compiled property getters for table row models, cached per type and property name.</summary>
internal sealed class PropertyGetterCache
{
    private readonly Dictionary<Type, Dictionary<string, PropertyInfo?>> propertyCache = [];
    private readonly Dictionary<Type, Dictionary<string, Func<object, object?>?>> getterCache = [];

    public Func<object, object?>? GetCachedGetter(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] Type type,
        string propertyName)
    {
        if (string.IsNullOrEmpty(propertyName))
        {
            return null;
        }

        if (!getterCache.TryGetValue(type, out var typeGetters))
        {
            typeGetters = new Dictionary<string, Func<object, object?>?>(StringComparer.Ordinal);
            getterCache[type] = typeGetters;
        }

        if (typeGetters.TryGetValue(propertyName, out var cachedGetter))
        {
            return cachedGetter;
        }

        var prop = GetCachedProperty(type, propertyName);
        if (prop == null || !prop.CanRead)
        {
            typeGetters[propertyName] = null;
            return null;
        }

        var param = Expression.Parameter(typeof(object), "item");
        var castParam = Expression.Convert(param, type);
        var propertyAccess = Expression.Property(castParam, prop);
        var castResult = Expression.Convert(propertyAccess, typeof(object));
        Func<object, object?> getter = Expression.Lambda<Func<object, object?>>(castResult, param).Compile();

        typeGetters[propertyName] = getter;
        return getter;
    }

    private PropertyInfo? GetCachedProperty(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)] Type type,
        string propertyName)
    {
        if (!propertyCache.TryGetValue(type, out var typeProperties))
        {
            typeProperties = new Dictionary<string, PropertyInfo?>(StringComparer.Ordinal);
            propertyCache[type] = typeProperties;
        }

        if (!typeProperties.TryGetValue(propertyName, out var prop))
        {
            prop = type.GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
            typeProperties[propertyName] = prop;
        }

        return prop;
    }
}
