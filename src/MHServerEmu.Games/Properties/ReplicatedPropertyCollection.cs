using Gazillion;
using MHServerEmu.Core.Extensions;
using MHServerEmu.Core.Logging;
using MHServerEmu.Core.Memory;
using MHServerEmu.Core.Serialization;
using MHServerEmu.Games.Common;
using MHServerEmu.Games.Entities;
using MHServerEmu.Games.GameData;
using MHServerEmu.Games.GameData.Prototypes;
using MHServerEmu.Games.Network;

namespace MHServerEmu.Games.Properties
{
    public class ReplicatedPropertyCollection : PropertyCollection, IArchiveMessageHandler
    {
        private IArchiveMessageDispatcher _messageDispatcher = null;
        private AOINetworkPolicyValues _interestPolicies;

        // Collections whose values are added to what is sent to clients that do not own the entity.
        // The server already has them as children, and the owner's client calculates them on its own.
        private List<PropertyCollection> _nonOwnerExtras;

        private ulong _replicationId = IArchiveMessageDispatcher.InvalidReplicationId;

        public ulong ReplicationId { get => _replicationId; }
        public bool IsBound { get => _replicationId != IArchiveMessageDispatcher.InvalidReplicationId && _messageDispatcher != null; }

        public ReplicatedPropertyCollection() { }

        public override string ToString()
        {
            return $"{nameof(_replicationId)}: {_replicationId}\n{base.ToString()}";
        }

        public void Bind(IArchiveMessageDispatcher messageDispatcher, AOINetworkPolicyValues interestPolicies)
        {
            if (!Verify.IsNotNull(messageDispatcher)) return;

            if (IsBound)
            {
                Verify.IsTrue(_messageDispatcher == messageDispatcher, $"Already bound with replicationId {_replicationId} to {_messageDispatcher}");
                return;
            }

            _messageDispatcher = messageDispatcher;
            _interestPolicies = interestPolicies;
            _replicationId = messageDispatcher.RegisterMessageHandler(this, ref _replicationId);
        }

        public void Unbind()
        {
            _messageDispatcher?.UnregisterMessageHandler(this);
            _messageDispatcher = null;
            _replicationId = IArchiveMessageDispatcher.InvalidReplicationId;
        }

        public override void ResetForPool()
        {
            base.ResetForPool();

            Unbind();
            _interestPolicies = AOINetworkPolicyValues.AOIChannelNone;
            _nonOwnerExtras?.Clear();
        }

        /// <summary>
        /// Adds values from the provided <see cref="PropertyCollection"/> to what is sent to clients that do not own the entity.
        /// </summary>
        public bool AddNonOwnerExtra(PropertyCollection collection)
        {
            _nonOwnerExtras ??= new();

            if (_nonOwnerExtras.Contains(collection))
                return false;

            _nonOwnerExtras.Add(collection);
            SendNonOwnerExtraValues(collection);
            return true;
        }

        /// <summary>
        /// Stops adding values from the provided <see cref="PropertyCollection"/> to what is sent to clients that do not own the entity.
        /// </summary>
        public bool RemoveNonOwnerExtra(PropertyCollection collection)
        {
            if (_nonOwnerExtras == null || _nonOwnerExtras.Remove(collection) == false)
                return false;

            SendNonOwnerExtraValues(collection);
            return true;
        }

        public override bool SerializeWithDefault(Archive archive, PropertyCollection defaultCollection)
        {
            bool success = true;

            if (archive.IsReplication)
                success &= Serializer.Transfer(archive, ref _replicationId);
            
            success &= base.SerializeWithDefault(archive, defaultCollection);
            return success;
        }

        protected override bool SerializeBaseValuesForPacking(ref uint numProperties, Archive archive, PropertyCollection defaultCollection)
        {
            bool isForNonOwner = archive.IsReplication && archive.GetReplicationPolicyEnum().HasFlag(AOINetworkPolicyValues.AOIChannelOwner) == false;

            if (isForNonOwner == false || HasNonOwnerExtras == false)
                return base.SerializeBaseValuesForPacking(ref numProperties, archive, defaultCollection);

            bool success = true;

            using var valuesHandle = DictionaryPool<PropertyId, PropertyValue>.Get(out Dictionary<PropertyId, PropertyValue> values);
            GetNonOwnerValues(values);

            foreach (var kvp in values)
                success &= SerializePropertyForPacking(kvp, ref numProperties, archive, defaultCollection);

            return success;
        }

        public void OnEntityChangePlayerAOI(Player player, InterestTrackOperation operation,
            AOINetworkPolicyValues newInterestPolicies, AOINetworkPolicyValues previousInterestPolicies, AOINetworkPolicyValues archiveInterestPolicies)
        {
            // When an entity is added to AOI, its properties are serialized in the archive data.
            // Previous interest policies in this case would be none, so we need to add policies
            // from the archive to avoid sending the same data twice.
            previousInterestPolicies |= archiveInterestPolicies;
           
            // Check if any interest policies have been added
            AOINetworkPolicyValues addedInterestPolicies = newInterestPolicies & ~previousInterestPolicies;
            if (addedInterestPolicies == AOINetworkPolicyValues.AOIChannelNone)
                return;

            PropertyInfoTable propertyInfoTable = GameDatabase.PropertyInfoTable;

            // Send base values because the client aggregates values from gear, conditions, and other child collections on its own.
            // Sending aggregate values here would make the client count child collections twice.
            using var valuesHandle = DictionaryPool<PropertyId, PropertyValue>.Get(out Dictionary<PropertyId, PropertyValue> values);

            if (HasNonOwnerExtras && newInterestPolicies.HasFlag(AOINetworkPolicyValues.AOIChannelOwner) == false)
            {
                GetNonOwnerValues(values);
            }
            else
            {
                foreach (var kvp in BaseValues)
                    values[kvp.Key] = kvp.Value;
            }

            foreach (var kvp in values)
            {
                PropertyId id = kvp.Key;
                PropertyValue value = kvp.Value;
                PropertyInfo propertyInfo = propertyInfoTable.LookupPropertyInfo(id.Enum);
                PropertyInfoPrototype propertyInfoProto = propertyInfo.Prototype;

                // Skip properties that don't match the new interest policies
                if ((propertyInfoProto.RepNetwork & addedInterestPolicies) == AOINetworkPolicyValues.AOIChannelNone)
                    continue;

                // Skip properties that were already known with previous interest policies
                if ((propertyInfoProto.RepNetwork & previousInterestPolicies) != AOINetworkPolicyValues.AOIChannelNone)
                    continue;

                // Send newly applicable properties

                player.SendMessage(NetMessageSetProperty.CreateBuilder()
                    .SetReplicationId(ReplicationId)
                    .SetPropertyId(id.Raw.ReverseBits())
                    .SetValueBits(ConvertValueToBits(value, propertyInfo.DataType))
                    .Build());

                // NOTE: Properties that are no longer applicable are removed by the client on its own
            }
        }

        public override bool RemoveProperty(PropertyId id)
        {
            bool removed = base.RemoveProperty(id);
            if (removed) MarkPropertyRemoved(id);
            return removed;
        }

        public void SyncProperty(PropertyId id, out PropertyValue value)
        {
            // TODO: Figure out a way to fix mana getting out of sync properly and remove this kludge.
            value = this[id];
            MarkPropertyChanged(id, value, SetPropertyFlags.None);
        }

        protected override bool SetPropertyValue(PropertyId id, PropertyValue value, SetPropertyFlags flags = SetPropertyFlags.None)
        {
            bool changed = base.SetPropertyValue(id, value, flags);
            if (changed) MarkPropertyChanged(id, value, flags);
            return changed;
        }

        private void MarkPropertyChanged(PropertyId id, PropertyValue value, SetPropertyFlags flags)
        {
            if (_messageDispatcher == null || _messageDispatcher.CanSendArchiveMessages == false) return;

            // Get replication policy for this property
            PropertyInfo propertyInfo = GameDatabase.PropertyInfoTable.LookupPropertyInfo(id.Enum);
            AOINetworkPolicyValues interestFilter = propertyInfo.Prototype.RepNetwork & _interestPolicies;
            if (interestFilter == AOINetworkPolicyValues.AOIChannelNone) return;

            // Check if any there are any interested clients
            using var interestedClientListHandle = ListPool<PlayerConnection>.Get(out List<PlayerConnection> interestedClientList);
            if (_messageDispatcher.GetInterestedClients(interestedClientList, interestFilter))
            {
                // Clients that do not own this entity may need a different value
                if (HasNonOwnerExtras && propertyInfo.SupportsNonOwnerExtras)
                {
                    SendNonOwnerValue(id, propertyInfo, interestFilter);
                    RemoveNonOwnerClients(interestedClientList);

                    if (interestedClientList.Count == 0)
                        return;
                }

                // Send update to interested
                using var builderHandle = ProtobufBuilderPool<NetMessageSetProperty.Builder>.Get(out var builder);
                var setPropertyMessage = builder.SetReplicationId(ReplicationId)
                    .SetPropertyId(id.Raw.ReverseBits())    // In NetMessageSetProperty all bits are reversed rather than bytes
                    .SetValueBits(ConvertValueToBits(value, propertyInfo.DataType))
                    .Build();

                _messageDispatcher.Game.NetworkManager.SendMessageToMultiple(interestedClientList, setPropertyMessage);
            }
        }

        private void MarkPropertyRemoved(PropertyId id)
        {
            if (_messageDispatcher == null || _messageDispatcher.CanSendArchiveMessages == false) return;

            // Get replication policy for this property
            PropertyInfo propertyInfo = GameDatabase.PropertyInfoTable.LookupPropertyInfo(id.Enum);
            AOINetworkPolicyValues interestFilter = propertyInfo.Prototype.RepNetwork & _interestPolicies;
            if (interestFilter == AOINetworkPolicyValues.AOIChannelNone) return;

            // Check if any there are any interested clients
            using var interestedClientListHandle = ListPool<PlayerConnection>.Get(out List<PlayerConnection> interestedClientList);
            if (_messageDispatcher.GetInterestedClients(interestedClientList, interestFilter))
            {
                // Clients that do not own this entity may still have a value from extra collections
                if (HasNonOwnerExtras && propertyInfo.SupportsNonOwnerExtras)
                {
                    SendNonOwnerValue(id, propertyInfo, interestFilter);
                    RemoveNonOwnerClients(interestedClientList);

                    if (interestedClientList.Count == 0)
                        return;
                }

                // Send update to interested
                using var builderHandle = ProtobufBuilderPool<NetMessageRemoveProperty.Builder>.Get(out var builder);
                var removePropertyMessage = builder.SetReplicationId(ReplicationId)
                    .SetPropertyId(id.Raw.ReverseBits())    // In NetMessageRemoveProperty all bits are reversed rather than bytes
                    .Build();

                _messageDispatcher.Game.NetworkManager.SendMessageToMultiple(interestedClientList, removePropertyMessage);
            }
        }

        private bool HasNonOwnerExtras { get => _nonOwnerExtras != null && _nonOwnerExtras.Count > 0; }

        /// <summary>
        /// Returns the value of a property as it should be seen by clients that do not own this entity. Returns <see langword="false"/> if there is no value.
        /// </summary>
        private bool GetNonOwnerValue(PropertyId id, PropertyInfo propertyInfo, out PropertyValue value)
        {
            bool hasValue = GetBaseValue(id, out value);

            if (propertyInfo.SupportsNonOwnerExtras == false || _nonOwnerExtras == null)
                return hasValue;

            foreach (PropertyCollection extra in _nonOwnerExtras)
            {
                if (extra.HasProperty(id) == false)
                    continue;

                PropertyValue extraValue = extra[id];

                if (hasValue == false)
                    value = extraValue;
                else if (propertyInfo.DataType == PropertyDataType.Integer)
                    value = value.RawLong + extraValue.RawLong;
                else
                    value = value.RawFloat + extraValue.RawFloat;

                hasValue = true;
            }

            return hasValue;
        }

        /// <summary>
        /// Adds all values as they should be seen by clients that do not own this entity to the provided <see cref="Dictionary{TKey, TValue}"/>.
        /// </summary>
        private void GetNonOwnerValues(Dictionary<PropertyId, PropertyValue> values)
        {
            PropertyInfoTable propertyInfoTable = GameDatabase.PropertyInfoTable;

            foreach (var kvp in BaseValues)
                values[kvp.Key] = kvp.Value;

            foreach (PropertyCollection extra in _nonOwnerExtras)
            {
                foreach (var kvp in extra)
                {
                    PropertyInfo propertyInfo = propertyInfoTable.LookupPropertyInfo(kvp.Key.Enum);
                    if (propertyInfo.SupportsNonOwnerExtras && GetNonOwnerValue(kvp.Key, propertyInfo, out PropertyValue value))
                        values[kvp.Key] = value;
                }
            }
        }

        /// <summary>
        /// Sends current values of all properties in the provided extra <see cref="PropertyCollection"/> to clients that do not own this entity.
        /// </summary>
        private void SendNonOwnerExtraValues(PropertyCollection extra)
        {
            if (_messageDispatcher == null || _messageDispatcher.CanSendArchiveMessages == false) return;

            foreach (var kvp in extra)
            {
                PropertyInfo propertyInfo = GameDatabase.PropertyInfoTable.LookupPropertyInfo(kvp.Key.Enum);
                if (propertyInfo.SupportsNonOwnerExtras == false)
                    continue;

                SendNonOwnerValue(kvp.Key, propertyInfo, propertyInfo.Prototype.RepNetwork & _interestPolicies);
            }
        }

        /// <summary>
        /// Sends the current value of a property to clients that do not own this entity.
        /// </summary>
        private void SendNonOwnerValue(PropertyId id, PropertyInfo propertyInfo, AOINetworkPolicyValues interestFilter)
        {
            interestFilter &= ~AOINetworkPolicyValues.AOIChannelOwner;
            if (interestFilter == AOINetworkPolicyValues.AOIChannelNone || _messageDispatcher is not Entity entity)
                return;

            using var clientListHandle = ListPool<PlayerConnection>.Get(out List<PlayerConnection> clientList);
            if (entity.Game.NetworkManager.GetInterestedClients(clientList, entity, interestFilter, true) == false)
                return;

            if (GetNonOwnerValue(id, propertyInfo, out PropertyValue value))
            {
                using var builderHandle = ProtobufBuilderPool<NetMessageSetProperty.Builder>.Get(out var builder);
                var setPropertyMessage = builder.SetReplicationId(ReplicationId)
                    .SetPropertyId(id.Raw.ReverseBits())
                    .SetValueBits(ConvertValueToBits(value, propertyInfo.DataType))
                    .Build();

                entity.Game.NetworkManager.SendMessageToMultiple(clientList, setPropertyMessage);
            }
            else
            {
                using var builderHandle = ProtobufBuilderPool<NetMessageRemoveProperty.Builder>.Get(out var builder);
                var removePropertyMessage = builder.SetReplicationId(ReplicationId)
                    .SetPropertyId(id.Raw.ReverseBits())
                    .Build();

                entity.Game.NetworkManager.SendMessageToMultiple(clientList, removePropertyMessage);
            }
        }

        private void RemoveNonOwnerClients(List<PlayerConnection> clientList)
        {
            if (_messageDispatcher is not Entity entity)
                return;

            for (int i = clientList.Count - 1; i >= 0; i--)
            {
                if (entity.IsOwnedBy(clientList[i].Player.Id) == false)
                    clientList.RemoveAt(i);
            }
        }
    }
}
