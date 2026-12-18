using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.ExceptionServices;

// Test-only cleanup for disposable ACL fixtures. This helper is compiled by the focused
// test script; the production-loaded offline builder API exposes no fixture recovery method.
public static class OfflineNuGetSnapshotFixtureRecovery
{
    private const BindingFlags InstanceNonPublic = BindingFlags.Instance | BindingFlags.NonPublic;
    private const BindingFlags StaticNonPublic = BindingFlags.Static | BindingFlags.NonPublic;

    public static void Restore(object lease)
    {
        if (lease == null) throw new InvalidOperationException("fixture_recovery_lease_missing");
        Type leaseType = lease.GetType();
        if (!GetProperty<bool>(leaseType, lease, "LockAttempted") || GetProperty<bool>(leaseType, lease, "SecurityRestored"))
            throw new InvalidOperationException("fixture_recovery_state_invalid");

        FieldInfo statesField = leaseType.GetField("securityStates", InstanceNonPublic);
        IList states = statesField == null ? null : statesField.GetValue(lease) as IList;
        if (states == null || states.Count == 0) throw new InvalidOperationException("fixture_recovery_state_missing");

        Assembly assembly = leaseType.Assembly;
        Type snapshotType = assembly.GetType("HostAgent.OfflineBuild.OfflineNuGetFeedSnapshot", true);
        MethodInfo verifyIdentity = RequiredMethod(snapshotType, "VerifyIdentity");
        MethodInfo setDacl = RequiredMethod(snapshotType, "SetDacl");
        MethodInfo verifyDescriptor = RequiredMethod(snapshotType, "VerifyDescriptor");
        MethodInfo verifyOriginalDescriptor = RequiredMethod(snapshotType, "VerifyOriginalDescriptor");

        List<object> ordered = new List<object>();
        foreach (object state in states) ordered.Add(state);
        ordered.Sort((left, right) => Depth(right).CompareTo(Depth(left)));
        foreach (object state in ordered)
        {
            object handle = Field(state, "Handle");
            Invoke(verifyIdentity, null, handle, Field(state, "VolumeSerial"), Field(state, "FileId"), Field(state, "RelativePath"));
            Invoke(setDacl, null, handle, Field(state, "OriginalDacl"), true);
            Invoke(verifyDescriptor, null, state, Field(state, "OriginalDaclProtectedVersion"), true);
        }

        object root = null;
        foreach (object state in ordered)
        {
            if (GetField<bool>(state, "IsDirectory") && String.IsNullOrEmpty(GetField<string>(state, "RelativePath")))
            {
                root = state;
                break;
            }
        }
        if (root == null) throw new InvalidOperationException("fixture_recovery_root_missing");
        Invoke(setDacl, null, Field(root, "Handle"), Field(root, "OriginalDacl"), Field(root, "OriginalDaclProtected"));
        Invoke(verifyOriginalDescriptor, null, root);

        ordered.Remove(root);
        ordered.Sort((left, right) => Depth(left).CompareTo(Depth(right)));
        foreach (object state in ordered)
        {
            Invoke(setDacl, null, Field(state, "Handle"), Field(state, "OriginalDacl"), Field(state, "OriginalDaclProtected"));
            Invoke(verifyOriginalDescriptor, null, state);
        }

        SetProperty(leaseType, lease, "FullyLockedAndVerified", false);
        SetProperty(leaseType, lease, "RetainWork", false);
        SetProperty(leaseType, lease, "SecurityRestored", true);
    }

    private static MethodInfo RequiredMethod(Type type, string name)
    {
        MethodInfo method = type.GetMethod(name, StaticNonPublic);
        if (method == null) throw new MissingMethodException(type.FullName, name);
        return method;
    }

    private static object Field(object instance, string name)
    {
        FieldInfo field = instance.GetType().GetField(name, InstanceNonPublic);
        if (field == null) throw new MissingFieldException(instance.GetType().FullName, name);
        return field.GetValue(instance);
    }

    private static T GetField<T>(object instance, string name) => (T)Field(instance, name);

    private static T GetProperty<T>(Type type, object instance, string name)
    {
        PropertyInfo property = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (property == null) throw new MissingMemberException(type.FullName, name);
        return (T)property.GetValue(instance);
    }

    private static void SetProperty(Type type, object instance, string name, object value)
    {
        PropertyInfo property = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        MethodInfo setter = property == null ? null : property.GetSetMethod(true);
        if (setter == null) throw new MissingMethodException(type.FullName, "set_" + name);
        Invoke(setter, instance, value);
    }

    private static int Depth(object state)
    {
        string path = GetField<string>(state, "RelativePath");
        bool isDirectory = GetField<bool>(state, "IsDirectory");
        if (String.IsNullOrEmpty(path)) return 0;
        int depth = 1;
        foreach (char character in path)
            if (character == '\\' || character == '/') depth++;
        return isDirectory ? depth : depth + 1;
    }

    private static object Invoke(MethodInfo method, object target, params object[] arguments)
    {
        try { return method.Invoke(target, arguments); }
        catch (TargetInvocationException exception) when (exception.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
    }
}
