using System;
using System.Runtime.InteropServices;
using Unity.MemoryProfiler.Editor.Format;
using static Unity.MemoryProfiler.Editor.CachedSnapshot;
using Unity.MemoryProfiler.Editor.Managed;
using System.Collections.Generic;
using Unity.MemoryProfiler.Editor.UI.PathsToRoot;
using Unity.MemoryProfiler.Editor.Diagnostics;
using Unity.MemoryProfiler.Editor.Containers;

using Debug = UnityEngine.Debug;


#if !ENTITY_ID_CHANGED_SIZE
// the official EntityId lives in the UnityEngine namespace, which might be be added as a using via the IDE,
// so to avoid mistakenly using a version of this struct with the wrong size, alias it here.
using EntityId = Unity.MemoryProfiler.Editor.EntityId;
#else
using EntityId = UnityEngine.EntityId;
// This should be greyed out by the IDE, otherwise you're missing an alias above
using UnityEngine;
#endif


namespace Unity.MemoryProfiler.Editor
{
    internal enum ObjectDataType
    {
        Unknown,
        Value,
        Object,
        Array,
        BoxedValue,
        ReferenceObject,
        ReferenceArray,
        Type,
        NativeObject,
        NativeAllocation,
        GCHandle,
        Scene,
        Prefab,
    }

    internal enum CodeType
    {
        Native,
        Managed,
        Unknown,
        Count,
    }

    internal class ObjectDataParent
    {
        public ObjectData Obj;
        public int iField;
        public long arrayIndex;
        /// <summary>
        /// true means it should display the value/target of the field. False means it should display the owning object
        /// </summary>
        public bool expandToTarget;
        public ObjectDataParent(ObjectData obj, int iField, long arrayIndex, bool expandToTarget)
        {
            this.Obj = obj;
            this.iField = iField;
            this.arrayIndex = arrayIndex;
            this.expandToTarget = expandToTarget;
        }
    }
    internal struct ObjectData
    {
#if ENTITY_ID_STRUCT_AVAILABLE && !ENTITY_ID_CHANGED_SIZE
        static ObjectData()
        {
            Checks.IsTrue((typeof(EntityId) != typeof(UnityEngine.EntityId)), "The wrong type of EntityId struct is used, probably due to accidentally adding a 'using UnityEngine;' to this file.");
        }
#endif

        private void SetManagedType(CachedSnapshot snapshot, int iType)
        {
            m_data.managed.iType = iType;
        }

        public static EntityId InvalidInstanceID
        {
            get
            {
                return CachedSnapshot.NativeObjectEntriesCache.InstanceIDNone;
            }
        }
        private ObjectDataType m_dataType;
        /// <summary>
        /// used for reference object/array and value to hold the owning object.
        /// </summary>
        public ObjectDataParent Parent { get; private set; }
        public ObjectData displayObject
        {
            get
            {
                if (Parent != null && !Parent.expandToTarget)
                {
                    return Parent.Obj.displayObject;
                }
                return this;
            }
        }
        [StructLayout(LayoutKind.Explicit)]
        public struct Data
        {
            [StructLayout(LayoutKind.Sequential)]
            public struct Managed
            {
                public ulong objectPtr;
                public int iType;
            }
            [StructLayout(LayoutKind.Sequential)]
            public struct Native
            {
                public long index;
            }
            [FieldOffset(0)] public Managed managed;
            [FieldOffset(0)] public Native native;
        }
        private Data m_data;
        public int managedTypeIndex
        {
            get
            {
                switch (m_dataType)
                {
                    case ObjectDataType.Array:
                    case ObjectDataType.BoxedValue:
                    case ObjectDataType.Object:
                    case ObjectDataType.ReferenceArray:
                    case ObjectDataType.ReferenceObject:
                    case ObjectDataType.Value:
                    case ObjectDataType.Type:
                        return m_data.managed.iType;
                }

                return -1;
            }
        }
        public BytesAndOffset managedObjectData;

        public ObjectDataType dataType
        {
            get
            {
                return m_dataType;
            }
        }
        public long nativeObjectIndex
        {
            get
            {
                if (m_dataType == ObjectDataType.NativeObject)
                {
                    return m_data.native.index;
                }
                return -1;
            }
        }
        public long nonObjectIndex
        {
            get
            {
                if (m_dataType is ObjectDataType.GCHandle or ObjectDataType.Scene or ObjectDataType.Prefab or ObjectDataType.NativeAllocation)
                {
                    return m_data.native.index;
                }
                return -1;
            }
        }
        public ulong hostManagedObjectPtr
        {
            get
            {
                switch (m_dataType)
                {
                    case ObjectDataType.Array:
                    case ObjectDataType.BoxedValue:
                    case ObjectDataType.Object:
                    case ObjectDataType.ReferenceArray:
                    case ObjectDataType.ReferenceObject:
                    case ObjectDataType.Value:
                        return m_data.managed.objectPtr;
                }
                return 0;
            }
        }

        public int fieldIndex
        {
            get
            {
                switch (m_dataType)
                {
                    case ObjectDataType.ReferenceArray:
                    case ObjectDataType.ReferenceObject:
                    case ObjectDataType.Value:
                        if (Parent != null)
                        {
                            return Parent.iField;
                        }
                        break;
                }
                return -1;
            }
        }
        public long arrayIndex
        {
            get
            {
                switch (m_dataType)
                {
                    case ObjectDataType.ReferenceArray:
                    case ObjectDataType.ReferenceObject:
                    case ObjectDataType.Value:
                        if (Parent != null)
                        {
                            return Parent.arrayIndex;
                        }
                        break;
                }
                return -1;
            }
        }
        public bool dataIncludeObjectHeader
        {
            get
            {
                switch (m_dataType)
                {
                    case ObjectDataType.Unknown:
                    case ObjectDataType.ReferenceObject:
                    case ObjectDataType.ReferenceArray:
                    case ObjectDataType.Value:
                    case ObjectDataType.Type:
                        return false;
                    case ObjectDataType.Array:
                    case ObjectDataType.Object:
                    case ObjectDataType.BoxedValue:
                        return true;
                }
                throw new Exception("Bad datatype");
            }
        }

        public bool IsValid
        {
            get
            {
                return m_dataType != ObjectDataType.Unknown;//return data.IsValid;
            }
        }

        public bool HasValidFieldOrArrayElementData(CachedSnapshot cs)
        {
            if (IsField() || IsArrayItem())
            {
                if (Parent.Obj.dataType == ObjectDataType.ReferenceObject)
                {
                    unsafe
                    {
                        if (Parent.Obj.managedObjectData.HeapSectionIndex == managedObjectData.HeapSectionIndex)
                        {
                            var bytesAreStatic = Parent.Obj.managedObjectData.AreStaticTypeFields;
                            OnDemandHeapSectionCache.HeapSectionCacheReferenceScope onDemandScopeToDispose = default;
                            if (!bytesAreStatic)
                                managedObjectData = managedObjectData.RefetchHeapBytes(cs, out onDemandScopeToDispose);

                            if (managedObjectData.TryReadPointer(out var ptr) == BytesAndOffset.PtrReadError.Success
                                && cs.FindHeapBytes(ptr, out managedObjectData, out var onDemandLoadedTemporaryHeapDataCopyToBeDisposedOfWhenDone))
                            {
                                using (onDemandLoadedTemporaryHeapDataCopyToBeDisposedOfWhenDone)
                                {
#if DEBUG_VALIDATION
                                    if (!managedObjectData.IsValid)
                                        Debug.LogError("Invalid object data");
#endif
                                }
                            }
                            if (!bytesAreStatic)
                                onDemandScopeToDispose.Dispose();
                        }
                    }
                }
                switch (m_dataType)
                {
                    case ObjectDataType.Value:
                        return (managedObjectData.IsValid && managedObjectData.Bytes.IsCreated
                            && (managedObjectData.Bytes.Count - (long)managedObjectData.Offset) >= cs.TypeDescriptions.Size[managedTypeIndex]);
                    case ObjectDataType.ReferenceObject:
                    case ObjectDataType.ReferenceArray:
                    case ObjectDataType.Object:
                    case ObjectDataType.Array:
                    case ObjectDataType.BoxedValue:
                    case ObjectDataType.Type:
                        return (!managedObjectData.IsValid || !managedObjectData.Bytes.IsCreated
                            || ((ulong)managedObjectData.Bytes.Count - managedObjectData.Offset) >= 8UL);
                    case ObjectDataType.NativeObject:
                    case ObjectDataType.NativeAllocation:
                        return true;
                    case ObjectDataType.Unknown:
                    case ObjectDataType.GCHandle:
                    default:
                        return false;
                }
            }
            return false;
        }


        public ObjectFlags GetFlags(CachedSnapshot cs)
        {
            switch (dataType)
            {
                case ObjectDataType.NativeObject:
                    return cs.NativeObjects.Flags[nativeObjectIndex];
                case ObjectDataType.Unknown:
                case ObjectDataType.Value:
                case ObjectDataType.Object:
                case ObjectDataType.Array:
                case ObjectDataType.BoxedValue:
                case ObjectDataType.ReferenceObject:
                case ObjectDataType.ReferenceArray:
                case ObjectDataType.Type:
                default:
                    return 0;
            }
        }

        public bool HasFields(CachedSnapshot cachedSnapshot)
        {
            return GetInstanceFieldCount(cachedSnapshot) > 0;
        }

        public bool TryGetObjectPointer(out ulong ptr)
        {
            switch (dataType)
            {
                case ObjectDataType.ReferenceArray:
                case ObjectDataType.ReferenceObject:
                case ObjectDataType.Object:
                case ObjectDataType.Array:
                case ObjectDataType.BoxedValue:
                case ObjectDataType.Value:
                    ptr = hostManagedObjectPtr;
                    return true;
                default:
                    ptr = 0;
                    return false;
            }
        }

        public ulong GetObjectPointer(CachedSnapshot snapshot, bool logError = true)
        {
            switch (dataType)
            {
                case ObjectDataType.ReferenceArray:
                case ObjectDataType.ReferenceObject:
                    return GetReferencePointer(snapshot);
                case ObjectDataType.Object:
                case ObjectDataType.Array:
                case ObjectDataType.BoxedValue:
                    return hostManagedObjectPtr;
                case ObjectDataType.Value:
                    ulong offset = 0;
                    bool isStatic = false;
                    if (IsField())
                    {
                        int fieldIdx = fieldIndex;
                        offset = (ulong)snapshot.FieldDescriptions.Offset[fieldIdx];
                        isStatic = snapshot.FieldDescriptions.IsStatic[fieldIdx] == 1;
                        if (isStatic)
                        {
                            offset = snapshot.TypeDescriptions.TypeInfoAddress[Parent.Obj.managedTypeIndex];
                            offset += (ulong)snapshot.TypeDescriptions.Size[Parent.Obj.managedTypeIndex];

                            if (snapshot.HasStaticFieldSlotsAndFlags)
                            {
                                // Static fields use their resolved slot offset (TypeDescriptionEntriesCache.GetStaticFieldSlotGroups), unique per field;
                                // FieldDescriptions.Offset is meaningless for statics.
                                var fieldOrdinal = FindOwningStaticFieldTypeAndOrdinal(snapshot, Parent.Obj.managedTypeIndex, fieldIdx, out var iOwningType);
                                if (iOwningType >= 0)
                                {
                                    var slotGroups = snapshot.TypeDescriptions.GetStaticFieldSlotGroups(snapshot, iOwningType);
                                    offset = snapshot.TypeDescriptions.TypeInfoAddress[iOwningType];
                                    offset += (ulong)snapshot.TypeDescriptions.Size[iOwningType];
                                    offset += (ulong)slotGroups[fieldOrdinal].SlotDataOffset;
                                }
                            }
                            else
                            {
                                var staticFieldIndices = snapshot.TypeDescriptions.FieldIndicesStatic[Parent.Obj.managedTypeIndex];

                                for (long i = 0; i < staticFieldIndices.Count; ++i)
                                {
                                    var cFieldIdx = staticFieldIndices[i];
                                    if (cFieldIdx == fieldIdx)
                                        break;
                                    offset += (ulong)snapshot.FieldDescriptions.Offset[cFieldIdx];
                                }
                            }
                        }
                    }
                    else if (arrayIndex >= 0) //compute our offset within the array
                    {
                        var arrayDataOffset = ManagedHeapArrayDataTools.GetArrayDataOffset(snapshot, snapshot.VirtualMachineInformation, Parent.Obj.managedTypeIndex);
                        offset += arrayDataOffset + (ulong)(arrayIndex * snapshot.TypeDescriptions.Size[managedTypeIndex]);
                    }

                    return isStatic ? offset : hostManagedObjectPtr + offset;
                case ObjectDataType.NativeObject:
                    return snapshot.NativeObjects.NativeObjectAddress[nativeObjectIndex];
                case ObjectDataType.NativeAllocation:
                    return snapshot.NativeAllocations.Address[m_data.native.index];
                case ObjectDataType.GCHandle:
                    return snapshot.GcHandles.Target[m_data.native.index];
                case ObjectDataType.Type:
                    if (m_data.managed.iType >= 0)
                        return snapshot.TypeDescriptions.TypeInfoAddress[m_data.managed.iType];
                    if (logError)
                        Debug.LogError("Requesting an object pointer on an invalid data type");
                    return 0;
                case ObjectDataType.Unknown:
                    // A CoreCLR PTR/FNPTR field has no TypeDescriptions row (TypeIndex -1), so its
                    // field ObjectData is Unknown by design (see TypeToSubDataType) rather than a
                    // real error condition — no pointer to identify it by, unlike every other case here.
                    return 0;
                default:
                    if (logError)
                        Debug.LogError("Requesting an object pointer on an invalid data type");
                    return 0;
            }
        }

        public ulong GetReferencePointer(CachedSnapshot snapshot)
        {
            switch (m_dataType)
            {
                case ObjectDataType.ReferenceObject:
                case ObjectDataType.ReferenceArray:
                    // Refresh heap bytes if needed before reading pointer
                    // do not pass an address as ReferenceObject and ReferenceArray are field types,
                    // and the address for the field is encoded via the offset in managedObjectData.
                    // If that is invalid, the address would be hostManagedObjectPtr + ((if array element) array element offset) + field offset
                    // But the field offset is that of a struct contained in a struct, we'd need to unroll the entire chain of structs to get the right offset,
                    // which is exactly what GetFieldByFieldDescriptionsIndex should have done before we got here.
                    // So either managedObjectData is valid and contains the right offset,
                    // or it's invalid and we'll fail to get heap bytes and return 0, which is the correct behavior in both cases.
                    if (snapshot.TryGetHeapBytesWithFastPath(managedObjectData, 0, out var refreshedBytes, out var onDemandRefScope))
                    {
                        using (onDemandRefScope)
                        {
                            if (refreshedBytes.TryReadPointer(out var ptr) == BytesAndOffset.PtrReadError.Success)
                                return ptr;
                        }
                    }
                    return 0;
                default:
                    UnityEngine.Debug.LogError("Requesting a reference pointer on an invalid data type");
                    return 0;
            }
        }

        public ObjectData GetBoxedValue(CachedSnapshot snapshot, bool expandToTarget)
        {
            switch (m_dataType)
            {
                case ObjectDataType.Object:
                case ObjectDataType.BoxedValue:
                    break;
                default:
                    UnityEngine.Debug.LogError("Requesting a boxed value on an invalid data type");
                    return Invalid;
            }
            ObjectData od = this;
            od.Parent = new ObjectDataParent(this, -1, -1, expandToTarget);
            od.m_dataType = ObjectDataType.Value;
            od.managedObjectData = od.managedObjectData.Add(snapshot.VirtualMachineInformation.ObjectHeaderSize);
            return od;
        }

        public ArrayInfo GetArrayInfo(CachedSnapshot snapshot)
        {
            switch (m_dataType)
            {
                case ObjectDataType.Array:
                    // If heap bytes are loaded, get array info directly
                    if (snapshot.ManagedHeapSections.HeapBytesLoaded)
                        return ManagedHeapArrayDataTools.GetArrayInfo(snapshot, managedObjectData, m_data.managed.iType);

                    // Heap bytes unloaded - try to get from cache first
                    var managedObjectIndex = GetManagedObjectIndex(snapshot);
                    if (managedObjectIndex >= 0 && snapshot.TableEntryNames?.TryGetArrayInfo(managedObjectIndex, out var cachedInfo) == true)
                    {
                        return cachedInfo;
                    }

                    if (snapshot.TryGetHeapBytesWithFastPath(managedObjectData, m_data.managed.objectPtr, out var refreshedBytes, out var onDemandRefScope))
                    {
                        using (onDemandRefScope)
                        {
                            if (refreshedBytes.IsValid)
                                return ManagedHeapArrayDataTools.GetArrayInfo(snapshot, refreshedBytes, m_data.managed.iType);
                        }
                    }
                    // Neither cache nor on-demand loading available
                    return null;
                case ObjectDataType.ReferenceObject:
                case ObjectDataType.ReferenceArray:
                case ObjectDataType.BoxedValue:
                case ObjectDataType.Value:
                    // unroll to actual array
                    return Parent?.Obj.GetArrayInfo(snapshot);
                case ObjectDataType.Unknown:
                case ObjectDataType.Type:
                case ObjectDataType.Object:
                case ObjectDataType.NativeObject:
                case ObjectDataType.NativeAllocation:
                case ObjectDataType.GCHandle:
                default:
                    Debug.LogError("Requesting Array info on an invalid data type");
                    return null;
            }
        }

        public ObjectData GetArrayElement(CachedSnapshot snapshot, long index, bool expandToTarget)
        {
            var arrayInfo = GetArrayInfo(snapshot);
            if (arrayInfo == null)
                return Invalid;
            return GetArrayElement(snapshot, arrayInfo, index, expandToTarget);
        }

        public ObjectData GetArrayElement(CachedSnapshot snapshot, ArrayInfo ai, long index, bool expandToTarget)
        {
            if (ai == null)
                return Invalid;

            switch (m_dataType)
            {
                case ObjectDataType.Array:
                case ObjectDataType.ReferenceArray:
                    break;
                default:
                    Debug.Log("Requesting an array element on an invalid data type");
                    return Invalid;
            }
            ObjectData o = new ObjectData();
            o.Parent = new ObjectDataParent(this, -1, index, expandToTarget);
            o.SetManagedType(snapshot, ai.ElementTypeDescription);
            o.m_data.managed.objectPtr = m_data.managed.objectPtr;
            o.m_dataType = TypeToSubDataType(snapshot, ai.ElementTypeDescription);

            // If heap bytes are available from ArrayInfo, use them
            // GetArrayElement does not actually read from heap bytes,
            // it just computes the BytesAndOffset for the element. Therefore we can use it directly.
            if (ai.Data.IsValid)
            {
                o.managedObjectData = ai.GetArrayElement((ulong)index);
                return o;
            }

            var arrayDataAddress = hostManagedObjectPtr;
            var bytesAndOffsetOfArrayData = managedObjectData;
            if (m_dataType is ObjectDataType.ReferenceArray)
            {
                arrayDataAddress = GetReferencePointer(snapshot);
                bytesAndOffsetOfArrayData = default;
            }
            if (snapshot.TryGetHeapBytesWithFastPath(bytesAndOffsetOfArrayData, arrayDataAddress, out var refreshedBytes, out var onDemandRefScope))
            {
                using (onDemandRefScope)
                {
                    if (refreshedBytes.IsValid)
                    {
                        o.managedObjectData = refreshedBytes.Add(ai.GetArrayElementAddressOffset(index));
                        // Yes, the returned BytesAndOffset are immediately invalid memory but contain the index of
                        // the heap section, so retrieval is fast if the data is needed.
                        return o;
                    }
                }
            }
            // No heap bytes available - return with invalid managedObjectData
            // Type info is still preserved for display purposes
            o.managedObjectData = default;
            return o;
        }

        public static ObjectDataType TypeToSubDataType(CachedSnapshot snapshot, int iType)
        {
            if (iType < 0)
                return ObjectDataType.Unknown;
            if (snapshot.TypeDescriptions.HasFlag(iType, TypeFlags.kArray))
                return ObjectDataType.ReferenceArray;
            else if (snapshot.TypeDescriptions.HasFlag(iType, TypeFlags.kValueType))
                return ObjectDataType.Value;
            else
                return ObjectDataType.ReferenceObject;
        }

        public static ObjectDataType TypeToDataType(CachedSnapshot snapshot, int iType)
        {
            if (iType < 0)
                return ObjectDataType.Unknown;
            if (snapshot.TypeDescriptions.HasFlag(iType, TypeFlags.kArray))
                return ObjectDataType.Array;
            else if (snapshot.TypeDescriptions.HasFlag(iType, TypeFlags.kValueType))
                return ObjectDataType.BoxedValue;
            else
                return ObjectDataType.Object;
        }

        // ObjectData is pointing to an object's field
        public bool IsField()
        {
            return Parent != null && Parent.iField >= 0;
        }

        // ObjectData is pointing to an item in an array
        public bool IsArrayItem()
        {
            return Parent != null && Parent.Obj.dataType == ObjectDataType.Array;
        }

        // Returns the name of the field this ObjectData is pointing at.
        // should be called only when IsField() return true
        public string GetFieldName(CachedSnapshot snapshot, bool truncateTypeName = false)
        {
            if (!IsField())
            {
                Debug.LogError("GetFieldName called on ObjectData that does not represent a field.");
                return "";
            }
            if (Parent.Obj.IsArrayItem())
            {
                return $"{Parent.Obj.GenerateArrayDescription(snapshot, truncateTypeName: truncateTypeName, includeTypeName: false)}.{snapshot.FieldDescriptions.FieldDescriptionName[Parent.iField]}";
            }
            else if (Parent.Obj.IsField())
            {
                return $"{Parent.Obj.GetFieldName(snapshot, truncateTypeName)}.{snapshot.FieldDescriptions.FieldDescriptionName[Parent.iField]}";
            }
            return snapshot.FieldDescriptions.FieldDescriptionName[Parent.iField];
        }

        // Returns the number of fields the object (that this ObjectData is currently pointing at) has
        public int GetInstanceFieldCount(CachedSnapshot snapshot)
        {
            switch (m_dataType)
            {
                case ObjectDataType.Object:
                case ObjectDataType.BoxedValue:
                case ObjectDataType.ReferenceObject:
                case ObjectDataType.Value:
                    if (managedTypeIndex < 0 || managedTypeIndex >= snapshot.TypeDescriptions.FieldIndicesInstance.SectionCount)
                        return 0;
                    return (int)snapshot.TypeDescriptions.FieldIndicesInstance[managedTypeIndex].Count;
                default:
                    return 0;
            }
        }

        // Returns a new ObjectData pointing to the object's (that this ObjectData is currently pointing at) field
        // using the field index from [0, GetInstanceFieldCount()[
        public ObjectData GetInstanceFieldByIndex(CachedSnapshot snapshot, int i)
        {
            int iField = snapshot.TypeDescriptions.FieldIndicesInstance[managedTypeIndex][i];
            return GetFieldByFieldDescriptionsIndex(snapshot, iField, true);
        }

        // Returns a new ObjectData pointing to the object's (that this ObjectData is currently pointing at) field
        // using a field index from snapshot.fieldDescriptions
        public ObjectData GetFieldByFieldDescriptionsIndex(CachedSnapshot snapshot, int iField, bool expandToTarget,
            int valueTypeFieldOwningITypeDescription = -1, int valueTypeFieldIndex = -1, int offsetFromManagedObjectDataStartToValueTypesField = 0)
        {
            bool fieldResidesOnNestedValueTypeField = valueTypeFieldOwningITypeDescription >= 0;
#if DEBUG_VALIDATION
            if (!fieldResidesOnNestedValueTypeField)
                Checks.CheckEquals(offsetFromManagedObjectDataStartToValueTypesField, 0);
#endif
            ObjectData obj = this;
            ulong objectPtr = m_data.managed.objectPtr;

            switch (m_dataType)
            {
                case ObjectDataType.ReferenceObject:
                case ObjectDataType.ReferenceArray:
                    objectPtr = GetReferencePointer(snapshot);
                    obj = FromManagedPointer(snapshot, objectPtr, managedTypeIndex);
                    if (!obj.IsValid)
                        return Invalid;
                    break;
                case ObjectDataType.Unknown: //skip unknown/uninitialized types as some snapshots will have them
                    return Invalid;
                case ObjectDataType.BoxedValue:
                    if (fieldResidesOnNestedValueTypeField && valueTypeFieldOwningITypeDescription != m_data.managed.iType)
                    {
                        obj = GetBoxedValue(snapshot, expandToTarget);
                    }
                    break;
                default:
                    break;
            }

            var fieldOffset = snapshot.FieldDescriptions.Offset[iField];
            var fieldType = snapshot.FieldDescriptions.TypeIndex[iField];
            bool isStatic = snapshot.FieldDescriptions.IsStatic[iField] == 1;
            switch (obj.m_dataType)
            {
                case ObjectDataType.Value:
                    if (!isStatic)
                        fieldOffset -= (int)snapshot.VirtualMachineInformation.ObjectHeaderSize;
                    break;
                case ObjectDataType.Object:
                case ObjectDataType.BoxedValue:
                    break;
                case ObjectDataType.Type:
                    if (!isStatic)
                    {
                        Debug.LogError("Requesting a non-static field on a type");
                        return Invalid;
                    }
                    break;
                default:
                    break;
            }

            ObjectData o = new ObjectData();
            o.Parent = new ObjectDataParent(obj, iField, -1, expandToTarget);
            o.SetManagedType(snapshot, fieldType);
            // CoreCLR array-shaped fields name the ELEMENT type in TypeIndex, but the field itself is always an array reference.
            var isArrayShapedField = snapshot.HasBackendManagedGraph
                && FieldDescriptionEntriesCache.IsArrayShapedElementType(snapshot.FieldDescriptions.ElementType[iField], snapshot.HasBackendManagedGraph);
            o.m_dataType = isArrayShapedField ? ObjectDataType.ReferenceArray : TypeToSubDataType(snapshot, fieldType);

            if (isStatic)
            {
                //the field requested might come from a base class. make sure we are using the right staticFieldBytes.
                var fieldIndex = FindOwningStaticFieldTypeAndOrdinal(snapshot, obj.m_data.managed.iType, iField, out var iOwningType);
                if (iOwningType < 0)
                {
                    Debug.LogError("Field requested is not owned by the type not any of its bases");
                    return Invalid;
                }
                o.m_data.managed.objectPtr = 0;
                if (snapshot.HasStaticFieldSlotsAndFlags)
                {
                    // Format v20+: TypeDescriptions_StaticFieldBytes is no longer populated: the field's
                    // value lives in TypeDescriptions_StaticFieldSlots instead, addressed by the
                    // field's ordinal among the owning type's own static fields (fieldIndex, found
                    // above) rather than by FieldDescriptions_Offset. A thread-static field can
                    // resolve to more than one slot (one per live thread); this API returns a single
                    // ObjectData, so it surfaces the first resolved slot rather than every thread's
                    // value - same simplification the Inspector already makes for any single-valued
                    // field display.
                    var blob = snapshot.TypeDescriptions.StaticFieldSlots[iOwningType];
                    var slotGroups = snapshot.TypeDescriptions.GetStaticFieldSlotGroups(snapshot, iOwningType);
                    var group = slotGroups[fieldIndex];
                    if (group.Count == 0)
                    {
                        // Unresolved (e.g. RVA/context static, or a not-yet-supported Mono/IL2CPP
                        // thread-static) - no bytes to point at, same as a type with no static data.
                        o.managedObjectData = default;
                    }
                    else
                    {
                        var typeSlotsData = new BytesAndOffset(blob, snapshot.VirtualMachineInformation.PointerSize, iOwningType, true);
                        o.managedObjectData = typeSlotsData.Add((ulong)group.SlotDataOffset);
                    }
                }
                else
                {
                    var typeStaticData = new BytesAndOffset(snapshot.TypeDescriptions.StaticFieldBytes[iOwningType], snapshot.VirtualMachineInformation.PointerSize, iOwningType, true);
                    o.managedObjectData = typeStaticData.Add((ulong)fieldOffset);
                }
            }
            else
            {
                o.m_data.managed.objectPtr = objectPtr;
                // obj's own bytes are absent for a backend-graph-only object with no byte-crawl entry
                // (see SnapshotData.md's "Degraded surface with no heap bytes") - no bytes to point at,
                // same as an unresolved static field above, rather than an error condition to throw on.
                o.managedObjectData = obj.managedObjectData.IsValid
                    ? obj.managedObjectData.Add((ulong)fieldOffset)
                    : default;
            }

            if (fieldResidesOnNestedValueTypeField)
            {
                // if fieldResidesOnNestedValueTypeField is true, we know that the field is on a value type within the fieldIndicesOwnedStatic.
                // We know the value type that contains this field as well as the field index, but we don't know the entire chain of potentially nested value types.
                // That chain needs reconstructing.

                // Cyclic struct layouts are forbidden so as soon as the parent's type matches the the Value Type owning the field,
                // the full (nested) value type chain has been successfully reconsturced.
                // A struct's static field of its own type is requested from that struct's Type object, which is not the nested value, even though its type matches.
                if (obj.m_dataType == ObjectDataType.Type || obj.m_data.managed.iType != valueTypeFieldOwningITypeDescription)
                {
                    // as long as the chain has not yet been reconstructed, recurse through the value type fields until it is.
                    // A static field's own top-level hop needs no subtraction here: the crawler already stores
                    // connection offsets relative to the static field's own start (offset 0), not the type's
                    // static-slots blob start, so group.SlotDataOffset must not be subtracted a second time.
                    if (!(isStatic && snapshot.HasStaticFieldSlotsAndFlags))
                        offsetFromManagedObjectDataStartToValueTypesField -= fieldOffset;
                    var fields = snapshot.TypeDescriptions.FieldIndicesInstance[fieldType];
                    for (long i = 0; i < fields.Count; i++)
                    {
                        var field = fields[i];
                        if (valueTypeFieldIndex != field)
                        {
                            var offset = snapshot.FieldDescriptions.Offset[field] - (int)snapshot.VirtualMachineInformation.ObjectHeaderSize;
                            if (offsetFromManagedObjectDataStartToValueTypesField < offset)
                                continue;
                            var type = snapshot.FieldDescriptions.TypeIndex[field];

                            // type is -1 for CoreCLR pointer/function-pointer fields; such a sibling is
                            // never a value type, so fall back to a pointer-sized field.
                            var size = type >= 0 && snapshot.TypeDescriptions.HasFlag(type, TypeFlags.kValueType) ? snapshot.TypeDescriptions.Size[type] : (int)snapshot.VirtualMachineInformation.PointerSize;
                            if (offsetFromManagedObjectDataStartToValueTypesField >= offset + size)
                                continue;
                        }
                        return o.GetFieldByFieldDescriptionsIndex(snapshot, field, expandToTarget, valueTypeFieldOwningITypeDescription, valueTypeFieldIndex, offsetFromManagedObjectDataStartToValueTypesField);
                    }
#if DEBUG_VALIDATION
                    // Diagnostic breadth for a failed-to-resolve chain: known reproducing case is a
                    // pointer-wrapper value type (System.IntPtr/UIntPtr, Void*) whose own instance-field
                    // list is empty or reported under a different offset convention, so the walk can't
                    // reach valueTypeFieldOwningITypeDescription. Gated so it doesn't fail unrelated
                    // tests via NUnit's unhandled-log-message check - see AGENTS.md.
                    Debug.LogWarning($"[deadend] accum={offsetFromManagedObjectDataStartToValueTypesField} " +
                        $"iField={iField}({snapshot.FieldDescriptions.FieldDescriptionName[iField]}) " +
                        $"fieldType={fieldType}({(fieldType >= 0 ? snapshot.TypeDescriptions.TypeDescriptionName[fieldType] : "-")}) " +
                        $"fields.Count={fields.Count} " +
                        $"vtOwner={valueTypeFieldOwningITypeDescription}({(valueTypeFieldOwningITypeDescription >= 0 ? snapshot.TypeDescriptions.TypeDescriptionName[valueTypeFieldOwningITypeDescription] : "-")}) " +
                        $"vtField={valueTypeFieldIndex}({(valueTypeFieldIndex >= 0 ? snapshot.FieldDescriptions.FieldDescriptionName[valueTypeFieldIndex] : "-")})");
                    for (long i = 0; i < fields.Count; i++)
                    {
                        var f = fields[i];
                        var ft = snapshot.FieldDescriptions.TypeIndex[f];
                        Debug.LogWarning($"[deadend]   sibling[{i}] field={f}({snapshot.FieldDescriptions.FieldDescriptionName[f]}) " +
                            $"rawOffset={snapshot.FieldDescriptions.Offset[f]} " +
                            $"type={ft}({(ft >= 0 ? snapshot.TypeDescriptions.TypeDescriptionName[ft] : "-")}) " +
                            $"isVT={(ft >= 0 && snapshot.TypeDescriptions.HasFlag(ft, TypeFlags.kValueType))} " +
                            $"matchesVtField={(valueTypeFieldIndex == f)}");
                    }
#endif
                    return Invalid;
                }
            }
            return o;
        }

        // A static field can be inherited: walk from requestingTypeIndex up through its bases to find
        // the type that actually owns iField (i.e. iField appears in that type's own
        // FieldIndicesOwnedStatic), since StaticFieldSlots/StaticFieldBytes are indexed per-owner, not
        // per-requester. Returns the owning type's own static-field ordinal for iField (its position in
        // FieldIndicesOwnedStatic[iOwningType]), or -1 if iField isn't a static field owned by
        // requestingTypeIndex or any of its bases.
        internal static int FindOwningStaticFieldTypeAndOrdinal(CachedSnapshot snapshot, int requestingTypeIndex, int iField, out int iOwningType)
        {
            iOwningType = requestingTypeIndex;
            while (iOwningType >= 0)
            {
                var ownedStaticFields = snapshot.TypeDescriptions.FieldIndicesOwnedStatic[iOwningType];
                for (long i = 0; i < ownedStaticFields.Count; i++)
                {
                    if (ownedStaticFields[i] == iField)
                        return (int)i;
                }
                iOwningType = snapshot.TypeDescriptions.BaseOrElementTypeIndex[iOwningType];
            }
            return -1;
        }

        /// <summary>
        /// Register a field as holding a reference to this object.
        /// This is meant to support reporting of the "References To" for this object with the field information that is holding the reference.
        /// The validity of using it in a different context is not explored.
        /// </summary>
        /// <param name="holdingField"></param>
        /// <param name="expandToTarget"></param>
        /// <returns>This object, now with a parent field.</returns>
        public ObjectData RegisterHoldingField(ObjectData holdingField, bool expandToTarget)
        {
            Debug.Assert(holdingField.IsField() || holdingField.IsArrayItem(), "Can only register holding fields for array items or fields");

            Parent = new ObjectDataParent(holdingField, holdingField.fieldIndex, holdingField.arrayIndex, expandToTarget);
            return this;
        }

        public EntityId GetEntityId(CachedSnapshot snapshot)
        {
            var nativeIndex = nativeObjectIndex;
            if (nativeIndex < 0)
            {
                var managedIndex = GetManagedObjectIndex(snapshot);
                if (managedIndex >= 0)
                {
                    nativeIndex = snapshot.CrawledData.ManagedObjects[managedIndex].NativeObjectIndex;
                }
            }

            if (nativeIndex >= 0)
            {
                return snapshot.NativeObjects.InstanceId[nativeIndex];
            }
            return CachedSnapshot.NativeObjectEntriesCache.InstanceIDNone;
        }

        public ObjectData GetBase(CachedSnapshot snapshot)
        {
            switch (m_dataType)
            {
                case ObjectDataType.ReferenceObject:
                case ObjectDataType.Object:
                case ObjectDataType.Type:
                case ObjectDataType.Value:
                case ObjectDataType.BoxedValue:
                    break;
                default:
                    UnityEngine.Debug.LogError("Requesting a base on an invalid data type");
                    return Invalid;
            }

            var b = snapshot.TypeDescriptions.BaseOrElementTypeIndex[m_data.managed.iType];
            if (b == snapshot.TypeDescriptions.ITypeValueType
                || b == snapshot.TypeDescriptions.ITypeObject
                || b == snapshot.TypeDescriptions.ITypeEnum
                || b == TypeDescriptionEntriesCache.ITypeInvalid)
                return Invalid;

            ObjectData o = this;
            o.SetManagedType(snapshot, b);
            return o;
        }

        public SourceIndex GetSourceLink(CachedSnapshot snapshot)
        {
            switch (dataType)
            {
                case ObjectDataType.Array:
                case ObjectDataType.Object:
                case ObjectDataType.BoxedValue:
                {
                    if (snapshot.CrawledData.MangedObjectIndexByAddress.TryGetValue(m_data.managed.objectPtr, out var idx))
                        return new SourceIndex(SourceIndex.SourceId.ManagedObject, idx);
                    break;
                }
                case ObjectDataType.Type:
                    return new SourceIndex(SourceIndex.SourceId.ManagedType, m_data.managed.iType);
                case ObjectDataType.NativeObject:
                    return new SourceIndex(SourceIndex.SourceId.NativeObject, m_data.native.index);
                case ObjectDataType.NativeAllocation:
                    return new SourceIndex(SourceIndex.SourceId.NativeAllocation, m_data.native.index);
                case ObjectDataType.ReferenceObject:
                case ObjectDataType.ReferenceArray:
                    var targetManagedObject = GetManagedObject(snapshot);
                    if (targetManagedObject.IsValid())
                        return new SourceIndex(SourceIndex.SourceId.ManagedObject, targetManagedObject.ManagedObjectIndex);
                    else
                        return new SourceIndex();
                case ObjectDataType.GCHandle:
                    return new SourceIndex(SourceIndex.SourceId.GCHandleIndex, m_data.native.index);
                case ObjectDataType.Scene:
                    return new SourceIndex(SourceIndex.SourceId.Scene, m_data.native.index);
                case ObjectDataType.Prefab:
                    return new SourceIndex(SourceIndex.SourceId.Prefab, m_data.native.index);
            }

            return new SourceIndex();
        }

        public ObjectData GetReferencedObject(CachedSnapshot snapshot)
        {
            switch (dataType)
            {
                case ObjectDataType.ReferenceObject:
                case ObjectDataType.ReferenceArray:
                {
                    ulong refPtr = GetReferencePointer(snapshot);
                    if (refPtr == 0)
                        return ObjectData.Invalid;
                    var obj = ObjectData.FromManagedPointer(snapshot, refPtr, managedTypeIndex);
                    if (obj.IsValid)
                    {
                        obj.Parent = Parent;
                    }
                    return obj;
                }
                default:
                    throw new Exception("GetReferencedObject was called on a instance of ObjectData which does not contain a reference object.");
            }
        }

        public ManagedObjectInfo GetManagedObject(CachedSnapshot snapshot)
        {
            switch (dataType)
            {
                case ObjectDataType.Array:
                case ObjectDataType.Object:
                case ObjectDataType.BoxedValue:
                {
                    if (snapshot.CrawledData.MangedObjectIndexByAddress.TryGetValue(m_data.managed.objectPtr, out var idx))
                    {
                        return snapshot.CrawledData.ManagedObjects[idx];
                    }
                    throw new Exception("Invalid object pointer used to query object list.");
                }
                case ObjectDataType.ReferenceObject:
                case ObjectDataType.ReferenceArray:
                {
                    ulong refPtr = GetReferencePointer(snapshot);
                    if (refPtr == 0)
                        return ManagedObjectInfo.Invalid;
                    if (snapshot.CrawledData.MangedObjectIndexByAddress.TryGetValue(refPtr, out var idx))
                    {
                        return snapshot.CrawledData.ManagedObjects[idx];
                    }
                    //do not throw, if the ref pointer is not valid the object might have been null-ed
                    return ManagedObjectInfo.Invalid;
                }
                case ObjectDataType.Value:
                {
                    if (Parent != null)
                    {
                        return Parent.Obj.GetManagedObject(snapshot);
                    }
                    throw new Exception("GetManagedObject was called on a instance of ObjectData which does not contain an managed object.");
                }
                case ObjectDataType.Type:
                {
                    // No Managed Object to be found behind a Type
                    return ManagedObjectInfo.Invalid;
                }
                default:
                    throw new Exception($"GetManagedObject was called on a instance of ObjectData which does not contain an managed object. ({dataType}, {hostManagedObjectPtr})");
            }
        }

        public long GetManagedObjectIndex(CachedSnapshot snapshot)
        {
            switch (dataType)
            {
                case ObjectDataType.Array:
                case ObjectDataType.Object:
                case ObjectDataType.BoxedValue:
                {
                    if (snapshot.CrawledData.MangedObjectIndexByAddress.TryGetValue(m_data.managed.objectPtr, out var idx))
                    {
                        return idx;
                    }


                    break;
                }
            }

            return -1;
        }

        public long GetNativeObjectIndex(CachedSnapshot snapshot)
        {
            switch (dataType)
            {
                case ObjectDataType.NativeObject:
                    return m_data.native.index;
            }

            return -1;
        }

        public static ObjectData Invalid
        {
            get
            {
                return new ObjectData();
            }
        }

        public string GetValueAsString(CachedSnapshot cachedSnapshot)
        {
            if (isManaged && IsField())
            {
                if (!managedObjectData.Bytes.IsCreated)
                    return "null";
                if (managedTypeIndex == cachedSnapshot.TypeDescriptions.ITypeString)
                {
                    // a string field is a reference so we first need to grab the actual object
                    var stringObject = GetReferencedObject(cachedSnapshot);
                    if (!stringObject.IsValid)
                        return "null";

                    // We only care about the preview or a short version of the string here.
                    return StringTools.GetPreviewOrReadFirstLine(GetManagedObject(cachedSnapshot), cachedSnapshot, false);
                }
                var refetchedHeapBytes = managedObjectData.RefetchHeapBytes(cachedSnapshot, out var onDemandLoadedTemporaryHeapDataCopyToBeDisposedOfWhenDone);
                using (onDemandLoadedTemporaryHeapDataCopyToBeDisposedOfWhenDone)
                {
                    if (managedTypeIndex == cachedSnapshot.TypeDescriptions.ITypeChar)
                        return refetchedHeapBytes.ReadChar().ToString();

                    if (managedTypeIndex == cachedSnapshot.TypeDescriptions.ITypeInt16)
                        return refetchedHeapBytes.ReadInt16().ToString();

                    if (managedTypeIndex == cachedSnapshot.TypeDescriptions.ITypeInt32)
                        return refetchedHeapBytes.ReadInt32().ToString();

                    if (managedTypeIndex == cachedSnapshot.TypeDescriptions.ITypeInt64)
                        return refetchedHeapBytes.ReadInt64().ToString();

                    if (managedTypeIndex == cachedSnapshot.TypeDescriptions.ITypeIntPtr)
                        return refetchedHeapBytes.ReadUInt64().ToString();

                    if (managedTypeIndex == cachedSnapshot.TypeDescriptions.ITypeBool)
                        return refetchedHeapBytes.ReadBoolean().ToString();

                    if (managedTypeIndex == cachedSnapshot.TypeDescriptions.ITypeSingle)
                        return refetchedHeapBytes.ReadSingle().ToString();

                    if (managedTypeIndex == cachedSnapshot.TypeDescriptions.ITypeByte)
                        return refetchedHeapBytes.ReadByte().ToString();

                    if (managedTypeIndex == cachedSnapshot.TypeDescriptions.ITypeDouble)
                        return refetchedHeapBytes.ReadDouble().ToString();

                    if (managedTypeIndex == cachedSnapshot.TypeDescriptions.ITypeUInt16)
                        return refetchedHeapBytes.ReadUInt16().ToString();

                    if (managedTypeIndex == cachedSnapshot.TypeDescriptions.ITypeUInt32)
                        return refetchedHeapBytes.ReadUInt32().ToString();

                    if (managedTypeIndex == cachedSnapshot.TypeDescriptions.ITypeUInt64)
                        return refetchedHeapBytes.ReadUInt64().ToString();
                }
            }
            return "";
        }

        internal string GetFieldDescription(CachedSnapshot cachedSnapshot, bool truncateTypeNames = false, bool addClassNameOfHoldingTypeOrObject = true, bool addFieldTypeInfo = true, bool addHoldingObjectInfo = true)
        {
            // void* or byte* on IntPtr or NativeCollections get simplified to their parent type.
            if ((managedTypeIndex == cachedSnapshot.TypeDescriptions.ITypeVoidPtr || managedTypeIndex == cachedSnapshot.TypeDescriptions.ITypeBytePtr)
                && Parent != null && (Parent.Obj.managedTypeIndex == cachedSnapshot.TypeDescriptions.ITypeIntPtr || cachedSnapshot.TypeDescriptions.IsNativeContainerType(Parent.Obj.managedTypeIndex)))
            {
                if (Parent.Obj.IsField())
                    return Parent.Obj.GetFieldDescription(cachedSnapshot, truncateTypeNames, addClassNameOfHoldingTypeOrObject, addFieldTypeInfo, addHoldingObjectInfo);

                if (Parent.Obj.IsArrayItem())
                    return Parent.Obj.GenerateArrayDescription(cachedSnapshot, truncateTypeNames, addClassNameOfHoldingTypeOrObject);
            }

            string parentType = string.Empty;
            string parentTypeSeparator = string.Empty;
            if (addClassNameOfHoldingTypeOrObject)
            {
                var parentIsArray = displayObject.m_dataType == ObjectDataType.Array;
                if (parentIsArray)
                {
                    var arrayInfo = GetArrayInfo(cachedSnapshot);
                    // Use the Element Type description as the array brackets are added by GetFieldName.
                    parentType = arrayInfo != null
                        ? cachedSnapshot.TypeDescriptions.TypeDescriptionName[arrayInfo.ElementTypeDescription]
                        : (displayObject.managedTypeIndex >= 0 ? cachedSnapshot.TypeDescriptions.TypeDescriptionName[displayObject.managedTypeIndex] : "<unknown array>");
                }
                else
                {
                    parentType = Parent?.Obj.GenerateTypeName(cachedSnapshot, truncateTypeNames);
                }

                if (parentType != null)
                {
                    if (parentIsArray)
                        parentType = truncateTypeNames ? PathsToRootDetailView.TruncateTypeName(parentType) : parentType;
                    else
                        // Separate parent type from field name with a dot if parent is not an array. For Arrays, GetFieldName will construct the brackets.
                        // Note: For Jagged Arrays, we have no hope of finding the parent in a non expensive way. I.e. we'd have to check references to find the parent, (or register it during crawling, which might not work if someone actively took a GCHandle on the sub array).
                        parentTypeSeparator = ".";
                }
            }
            var fieldType = managedTypeIndex >= 0 ? cachedSnapshot.TypeDescriptions.TypeDescriptionName[managedTypeIndex] : "<unknown>";
            var staticField = fieldIndex >= 0 && cachedSnapshot.FieldDescriptions.IsStatic[fieldIndex] == 1;

            fieldType = truncateTypeNames ? PathsToRootDetailView.TruncateTypeName(fieldType) : fieldType;
            var ret = $"{parentType}{parentTypeSeparator}{GetFieldName(cachedSnapshot)}";

            if (addFieldTypeInfo)
                ret += $" ({(staticField ? "static " : "instance ")}field type: {fieldType})";

            if (!addHoldingObjectInfo)
                return ret;

            var objectName = (Parent != null && !Parent.expandToTarget) ? Parent.Obj.Parent?.Obj.GenerateObjectName(cachedSnapshot) ?? Parent.Obj.GenerateObjectName(cachedSnapshot) : GenerateObjectName(cachedSnapshot);

            return ret + $" on object {objectName}";
        }

        public string GenerateObjectName(CachedSnapshot cachedSnapshot)
        {
            if (nativeObjectIndex != -1)
            {
                return $"{(cachedSnapshot.NativeObjects.GetNonEmptyObjectName(nativeObjectIndex))} {NativeObjectTools.ProduceNativeObjectId(nativeObjectIndex, cachedSnapshot)}";
            }

            if (m_dataType == ObjectDataType.NativeAllocation)
                return DetailFormatter.FormatPointer(GetObjectPointer(cachedSnapshot));

            if (m_dataType == ObjectDataType.GCHandle)
                return GetSourceLink(cachedSnapshot).GetName(cachedSnapshot);

            var managedObjectInfo = GetManagedObject(cachedSnapshot);
            if (managedObjectInfo.IsValid())
                return ManagedObjectTools.ProduceManagedObjectName(managedObjectInfo, cachedSnapshot, addInstanceId: true);

            return DetailFormatter.FormatPointer(GetObjectPointer(cachedSnapshot));
        }

        internal string GenerateArrayDescription(CachedSnapshot cachedSnapshot, bool truncateTypeName = false, bool includeTypeName = true)
        {
            var arrayObject = this;
            var arrayIndex = this.arrayIndex;
            while (arrayObject.m_dataType != ObjectDataType.Array && arrayObject.Parent != null)
            {
                arrayIndex = arrayObject.arrayIndex;
                arrayObject = arrayObject.Parent.Obj;
            }
            var arrayInfo = arrayObject.GetArrayInfo(cachedSnapshot);
            if (arrayInfo == null)
            {
                // Fallback when array info is not available (heap bytes unloaded and not in cache)
                var typeName = arrayObject.managedTypeIndex >= 0 ? cachedSnapshot.TypeDescriptions.TypeDescriptionName[arrayObject.managedTypeIndex] : "<unknown array>";
                return truncateTypeName ? UI.PathsToRoot.PathsToRootDetailView.TruncateTypeName(typeName) : typeName;
            }
            return arrayInfo.GenerateArrayDescription(cachedSnapshot, arrayIndex, truncateTypeName, includeTypeName);
        }

        public string GenerateTypeName(CachedSnapshot cachedSnapshot, bool truncateTypeName = false)
        {
            switch (displayObject.dataType)
            {
                case ObjectDataType.Array:
                case ObjectDataType.BoxedValue:
                case ObjectDataType.Object:
                case ObjectDataType.ReferenceArray:
                case ObjectDataType.Value:
                    var typeName = displayObject.managedTypeIndex < 0 ? "<unknown type>" : cachedSnapshot.TypeDescriptions.TypeDescriptionName[displayObject.managedTypeIndex];

                    return truncateTypeName ? PathsToRootDetailView.TruncateTypeName(typeName) : typeName;

                case ObjectDataType.ReferenceObject:
                {
                    var ptr = displayObject.GetReferencePointer(cachedSnapshot);
                    if (ptr != 0)
                    {
                        var obj = ObjectData.FromManagedPointer(cachedSnapshot, ptr, managedTypeIndex);
                        if (obj.IsValid && obj.managedTypeIndex != displayObject.managedTypeIndex)
                        {
                            var actualTypeName = cachedSnapshot.TypeDescriptions.TypeDescriptionName[displayObject.managedTypeIndex];
                            actualTypeName = truncateTypeName ? PathsToRootDetailView.TruncateTypeName(actualTypeName) : actualTypeName;
                            var fieldTypeName = cachedSnapshot.TypeDescriptions.TypeDescriptionName[obj.managedTypeIndex];
                            fieldTypeName = truncateTypeName ? PathsToRootDetailView.TruncateTypeName(fieldTypeName) : fieldTypeName;
                            return $"({fieldTypeName}) {actualTypeName}";
                        }
                    }

                    return cachedSnapshot.TypeDescriptions.TypeDescriptionName[displayObject.managedTypeIndex];
                }

                case ObjectDataType.Type:
                    var type = cachedSnapshot.TypeDescriptions.TypeDescriptionName[displayObject.managedTypeIndex];
                    type = truncateTypeName ? PathsToRootDetailView.TruncateTypeName(type) : type;
                    return $"Type {type}";
                case ObjectDataType.NativeObject:
                {
                    int iType = cachedSnapshot.NativeObjects.NativeTypeArrayIndex[displayObject.nativeObjectIndex];
                    return cachedSnapshot.NativeTypes.TypeName[iType];
                }
                case ObjectDataType.NativeAllocation:
                    return "Native Allocation:";
                case ObjectDataType.GCHandle:
                    return "GCHandle:";
                case ObjectDataType.Scene:
                    return "Scene:";
                case ObjectDataType.Prefab:
                    return "Prefab:";
                case ObjectDataType.Unknown:
                default:
                    return "<unintialized type>";
            }
        }

        public static ObjectData FromSourceLink(CachedSnapshot snapshot, SourceIndex source)
        {
            switch (source.Id)
            {
                case SourceIndex.SourceId.NativeObject:
                    return FromNativeObjectIndex(snapshot, (int)source.Index);
                case SourceIndex.SourceId.ManagedObject:
                    return FromManagedObjectIndex(snapshot, (int)source.Index);
                case SourceIndex.SourceId.ManagedType:
                    return FromManagedType(snapshot, (int)source.Index);
                case SourceIndex.SourceId.GfxResource:
                    return FromGfxResourceIndex(snapshot, (int)source.Index);
                case SourceIndex.SourceId.NativeAllocation:
                    return FromNativeAllocationIndex(snapshot, (int)source.Index);
                case SourceIndex.SourceId.GCHandleIndex:
                    return FromGCHandleIndex(snapshot, (int)source.Index);
                case SourceIndex.SourceId.ManagedRoot:
                    return FromManagedRootIndex(snapshot, source.Index);
                case SourceIndex.SourceId.ManagedHeapSection:
                    return FromManagedHeapSection(snapshot, source.Index);
                case SourceIndex.SourceId.Scene:
                    return FromSceneIndex(snapshot, (int)source.Index);
                case SourceIndex.SourceId.Prefab:
                    return FromPrefabIndex(snapshot, (int)source.Index);
                default:
                    return ObjectData.Invalid;
            }
        }

        private static ObjectData FromSceneIndex(CachedSnapshot snapshot, int index)
        {
            if (index < 0 || index >= snapshot.SceneRoots.SceneCount)
                return ObjectData.Invalid;
            ObjectData o = new ObjectData();
            o.m_dataType = ObjectDataType.Scene;
            o.m_data.native.index = index;
            return o;
        }

        private static ObjectData FromPrefabIndex(CachedSnapshot snapshot, int index)
        {
            if (index < 0 || index >= snapshot.SceneRoots.PrefabRootCount)
                return ObjectData.Invalid;
            ObjectData o = new ObjectData();
            o.m_dataType = ObjectDataType.Prefab;
            o.m_data.native.index = index;
            return o;
        }

        public static ObjectData FromManagedType(CachedSnapshot snapshot, int iType)
        {
            ObjectData o = new ObjectData();
            o.SetManagedType(snapshot, iType);
            o.m_dataType = ObjectDataType.Type;
            // Format v20+: TypeDescriptions_StaticFieldBytes is no longer populated; per-field values
            // are read from TypeDescriptions_StaticFieldSlots instead (see GetFieldByFieldDescriptionsIndex).
            // This whole-type blob isn't field-addressable on v20+, but still stands in for "does this
            // type have any resolved static data at all".
            var staticData = snapshot.HasStaticFieldSlotsAndFlags
                ? snapshot.TypeDescriptions.StaticFieldSlots[iType]
                : snapshot.TypeDescriptions.StaticFieldBytes[iType];
            o.managedObjectData = new BytesAndOffset(staticData, snapshot.VirtualMachineInformation.PointerSize, iType, true);
#if DEBUG_VALIDATION
            if (!o.managedObjectData.IsValid)
                Debug.LogError("Invalid object data");
#endif
            return o;
        }

        public static ObjectData FromGfxResourceIndex(CachedSnapshot snapshot, int index)
        {
            var rootReferenceId = snapshot.NativeGfxResourceReferences.RootId[index];
            if (rootReferenceId <= 0)
                return ObjectData.Invalid;

            // Lookup native object index associated with memory label root
            if (!snapshot.NativeObjects.RootReferenceIdToIndex.TryGetValue(rootReferenceId, out var nativeObjectIndex))
                return ObjectData.Invalid;

            return FromNativeObjectIndex(snapshot, nativeObjectIndex);
        }

        public static ObjectData FromNativeObjectIndex(CachedSnapshot snapshot, long index)
        {
            if (index < 0 || index >= snapshot.NativeObjects.Count)
                return ObjectData.Invalid;
            ObjectData o = new ObjectData();
            o.m_dataType = ObjectDataType.NativeObject;
            o.m_data.native.index = index;
            return o;
        }

        public static ObjectData FromNativeAllocationIndex(CachedSnapshot snapshot, int index)
        {
            if (index < 0 || index >= snapshot.NativeAllocations.Count)
                return ObjectData.Invalid;
            ObjectData o = new ObjectData();
            o.m_dataType = ObjectDataType.NativeAllocation;
            o.m_data.native.index = index;
            return o;
        }

        public static ObjectData FromGCHandleIndex(CachedSnapshot snapshot, int index)
        {
            if (index < 0 || index >= snapshot.GcHandles.UniqueCount)
                return ObjectData.Invalid;
            ObjectData o = new ObjectData();
            o.m_dataType = ObjectDataType.GCHandle;
            o.m_data.native.index = index;
            return o;
        }

        public static ObjectData FromManagedRootIndex(CachedSnapshot snapshot, long index)
        {
            if (index < 0 || index >= snapshot.ManagedRoots.Count)
                return ObjectData.Invalid;
            var managedObjectIndex = snapshot.CrawledData.ResolveManagedObjectIndexForManagedRoot(index);
            if (managedObjectIndex == ManagedData.InvalidObjectIndex)
                return ObjectData.Invalid;
            return FromManagedObjectIndex(snapshot, managedObjectIndex);
        }

        public static ObjectData FromManagedHeapSection(CachedSnapshot snapshot, long index)
        {
            if (index < 0 || index >= snapshot.ManagedHeapSections.Count)
                return ObjectData.Invalid;
            var managedObjectIndex = snapshot.CrawledData.ResolveManagedObjectIndexForManagedHeapSection(index);
            if (managedObjectIndex == ManagedData.InvalidObjectIndex)
                return ObjectData.Invalid;
            return FromManagedObjectIndex(snapshot, managedObjectIndex);
        }

        public static ObjectData FromManagedObjectInfo(CachedSnapshot snapshot, ManagedObjectInfo moi)
        {
            if (!moi.IsKnownType)
                return ObjectData.Invalid;
            ObjectData o = new ObjectData();
            o.m_dataType = TypeToDataType(snapshot, moi.ITypeDescription);// ObjectDataType.Object;
            o.m_data.managed.objectPtr = moi.PtrObject;
            o.SetManagedType(snapshot, moi.ITypeDescription);
            o.managedObjectData = moi.data;
#if DEBUG_VALIDATION
            if (!o.managedObjectData.IsValid)
                Debug.LogError("Invalid object data");
#endif
            return o;
        }

        public static ObjectData FromManagedObjectIndex(CachedSnapshot snapshot, long index)
        {
            if (index < 0 || index >= snapshot.CrawledData.ManagedObjects.Count)
                return ObjectData.Invalid;
            ref readonly var moi = ref snapshot.CrawledData.ManagedObjects[index];

            // ManagedObjectIndex == GCHandleIndex for index < UniqueCount only holds when the byte walk
            // built CrawledData.ManagedObjects; skip this self-consistency check otherwise.
            if (snapshot.CrawledData.ObjectIndicesMatchGCHandleOrder && index < snapshot.GcHandles.UniqueCount)
            {
                //When snapshotting we might end up getting some handle targets as they are about to be collected
                //we do restart the world temporarily this can cause us to end up with targets that are not present in the dumped heaps
                if (moi.PtrObject == 0)
                    return ObjectData.Invalid;

                if (moi.PtrObject != snapshot.GcHandles.Target[index])
                {
                    throw new Exception("bad object");
                }
            }

            return FromManagedObjectInfo(snapshot, moi);
        }

        public static ObjectData FromManagedPointer(CachedSnapshot snapshot, ulong ptr, int typeIndexOfTheFieldHoldingThePtr, int asTypeIndex = -1)
        {
            if (ptr == 0)
                return Invalid;
            if (snapshot.CrawledData.MangedObjectIndexByAddress.TryGetValue(ptr, out var idx))
            {
                return FromManagedObjectInfo(snapshot, snapshot.CrawledData.ManagedObjects[idx]);
            }
            else
            {
                var o = new ObjectData();
                o.m_data.managed.objectPtr = ptr;
                if (!snapshot.FindHeapBytes(ptr, out o.managedObjectData, out MemorySectionType memorySectionType,
                    out var onDemandScope) || memorySectionType == MemorySectionType.VirtualMachine)
                {
                    // Managed Objects can (afaik) not be found in VM Memory, so ignore that here
                    onDemandScope.Dispose();
                    return Invalid;
                }
                using (onDemandScope)
                {
                    if (o.managedObjectData.IsValid)
                    {
                        if (ManagedDataCrawler.TryParseObjectHeader(snapshot, ptr, out var info, o.managedObjectData, typeIndexOfTheFieldHoldingThePtr, ignoreErrorsBecauseObjectIsSpeculative: true))
                        {
                            if (asTypeIndex >= 0)
                            {
                                o.SetManagedType(snapshot, asTypeIndex);
                            }
                            else
                            {
                                o.SetManagedType(snapshot, info.ITypeDescription);
                            }

                            o.m_dataType = TypeToDataType(snapshot, info.ITypeDescription);
                            return o;
                        }
                    }
#if DEBUG_VALIDATION
                    else
                        Debug.LogError("Invalid object data");
#endif
                }
            }
            return Invalid;
        }

        public bool isNativeObject
        {
            get
            {
                return dataType switch
                {
                    ObjectDataType.NativeObject => true,
                    ObjectDataType.NativeAllocation => false,
                    _ => false,
                };
            }
        }
        public bool isManaged
        {
            get
            {
                switch (dataType)
                {
                    case ObjectDataType.Value:
                    case ObjectDataType.Object:
                    case ObjectDataType.Array:
                    case ObjectDataType.BoxedValue:
                    case ObjectDataType.ReferenceObject:
                    case ObjectDataType.ReferenceArray:
                    case ObjectDataType.Type:
                        return true;
                }
                return false;
            }
        }
        public CodeType codeType
        {
            get
            {
                switch (dataType)
                {
                    case ObjectDataType.Value:
                    case ObjectDataType.Object:
                    case ObjectDataType.Array:
                    case ObjectDataType.BoxedValue:
                    case ObjectDataType.ReferenceObject:
                    case ObjectDataType.ReferenceArray:
                    case ObjectDataType.Type:
                        return CodeType.Managed;
                    case ObjectDataType.NativeObject:
                    case ObjectDataType.NativeAllocation:
                        return CodeType.Native;
                    default:
                        return CodeType.Unknown;
                }
            }
        }

        public bool IsGameObject(CachedSnapshot cs)
        {
            return dataType is ObjectDataType.NativeObject && cs.NativeObjects.NativeTypeArrayIndex[nativeObjectIndex] == cs.NativeTypes.GameObjectIdx;
        }

        public bool IsTransform(CachedSnapshot cs)
        {
            return dataType is ObjectDataType.NativeObject && cs.TypeDescriptions.UnifiedTypeInfoNative[cs.NativeObjects.NativeTypeArrayIndex[nativeObjectIndex]].IsTransformType;
        }

        public bool IsRootTransform(CachedSnapshot cs)
        {
            return cs != null && cs.HasSceneRootsAndAssetbundles && IsTransform(cs)
                && cs.NativeObjects.Flags[nativeObjectIndex].HasFlag(ObjectFlags.IsRoot);
        }

        public bool IsSceneRootTransform(CachedSnapshot cs)
            => IsRootTransform(cs) && !cs.SceneRoots.NativeObjectIndexToPrefabRootIndex.ContainsKey(nativeObjectIndex);

        public bool IsRootGameObject(CachedSnapshot cs)
        {
            return cs != null && cs.HasSceneRootsAndAssetbundles && IsGameObject(cs)
                && cs.NativeObjects.Flags[nativeObjectIndex].HasFlag(ObjectFlags.IsRoot);
        }

        public bool IsSceneRootGameObject(CachedSnapshot cs)
            => IsRootGameObject(cs) && !cs.SceneRoots.NativeObjectIndexToPrefabRootIndex.ContainsKey(nativeObjectIndex);

        public string GetAssetPath(CachedSnapshot cs)
        {
            var sourceIndex = GetSourceLink(cs);
            if (cs.RootAndImpactInfo.SuccessfullyBuilt)
            {
                if (dataType is ObjectDataType.NativeObject && IsSceneRootTransform(cs))
                {
                    ref readonly var pathToRootStep = ref SourceIndexToRootAndImpactInfoMapper.GetNestedElement(in cs.RootAndImpactInfo.ShortestPathInfo, sourceIndex);
                    if (pathToRootStep.Root.Id is SourceIndex.SourceId.Scene)
                    {
                        return cs.SceneRoots.Path[pathToRootStep.Root.Index];
                    }
                }
                else if (dataType is ObjectDataType.Scene)
                    return cs.SceneRoots.Path[nonObjectIndex];
            }
            for (int i = 0; i < cs.SceneRoots.SceneIndexedRootTransformInstanceIds.SectionCount; i++)
            {
                for (int ii = 0; ii < cs.SceneRoots.SceneIndexedRootTransformInstanceIds[i].Count; ii++)
                {
                    if (cs.SceneRoots.SceneIndexedRootTransformInstanceIds[i][ii].Equals(sourceIndex))
                        return cs.SceneRoots.Path[i];
                }
            }
            return String.Empty;
        }

        public void GetAllReferencingObjects(CachedSnapshot cs, List<ObjectData> allReferencingObjects, HashSet<SourceIndex> foundSourceIndices = null, ObjectConnection.UnityObjectReferencesSearchMode searchMode = ObjectConnection.UnityObjectReferencesSearchMode.TreatAsOneObject)
        {
            ObjectConnection.GetAllReferencingObjects(cs, displayObject.GetSourceLink(cs), allReferencingObjects, foundSourceIndices, searchMode: searchMode);
        }

        public void GetAllReferencedObjects(CachedSnapshot cs, List<ObjectData> allReferencedObjects, bool treatUnityObjectsAsOneObject = true, bool addManagedObjectsWithFieldInfo = true, HashSet<SourceIndex> foundSourceIndices = null)
        {
            ObjectConnection.GetAllReferencedObjects(cs, displayObject.GetSourceLink(cs), allReferencedObjects, treatUnityObjectsAsOneObject, addManagedObjectsWithFieldInfo, foundSourceIndices);
        }

        public bool InvalidType()
        {
            return displayObject.dataType == ObjectDataType.Unknown;
        }

        public bool IsUnknownDataType()
        {
            return displayObject.dataType == ObjectDataType.Unknown;
        }
    }
}
