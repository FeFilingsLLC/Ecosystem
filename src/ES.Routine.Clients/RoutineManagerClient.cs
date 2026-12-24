using Fe.Attributes;
using Fe.Core;
using Fe.Core.ClassFactory;
using Fe.Core.Interfaces.Registry;
using Fe.Proto.Clients;
using Fe.Proto.TimeKeeping;
using Google.Protobuf.Collections;
using Grpc.Core;
using Grpc.Net.Client;
using System;
using System.Collections.Generic;
using System.Net;
using System.Text;

namespace ES.Routine.Clients
{
    public class RoutineManagerClient
    {
        #region Constants
        public const int MAX_MESSAGE_LENGTH = 100 * 1024 * 1024; // 100 MB
        #endregion

        #region Members
        private ES.Proto.Routine.esroutine.esroutineClient _client;
        ClientId _clientId = new ClientId() { Id = "CenterConsole" }; 
        #endregion

        #region Properties
        private ES.Proto.Routine.esroutine.esroutineClient Client
        {
            get
            {
                if (_client == null)
                {
                    if (!Connect())
                        throw new Exception("Failed to connect to the service");
                }

                return _client;
            }
        }
        #endregion

        #region Constructor
        public RoutineManagerClient()
        {

        }
        #endregion

        #region Methods
        private TimeStamp GetCurrentTimeStamp()
        {
            var now = DateTime.UtcNow;
            return new TimeStamp() { Unixtime = (ulong)DateTime.UtcNow.Ticks };
        }
        private string BuildMessageString(RepeatedField<string> msgs)
        {
            StringBuilder sb = new StringBuilder();

            foreach (var msg in msgs)
                sb.AppendLine(msg);

            return sb.ToString();
        }

        public bool AddRoutine(ES.Proto.Routine.Routine routine)
        {
            try
            {
                var request = new ES.Proto.Routine.CreateRoutineRequest() { Routine = routine, Clientid = _clientId, Timestamp = GetCurrentTimeStamp()};

                var reply = Client.CreateRoutine(request);

                if (!reply.Status.Success)
                {
                    Logging.Warn($"Failed to add routine, service returned failure status with message: {BuildMessageString(reply.Status.Messages)}");

                    return false;
                }
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to add routine", exc);

                return false;
            }

            return true;
        }

        public bool UpdateRoutine(ES.Proto.Routine.Routine routine)
        {
            try
            {
                var request = new ES.Proto.Routine.UpdateRoutineRequest() { Routine = routine, Clientid = _clientId, Timestamp = GetCurrentTimeStamp() };

                var reply = Client.UpdateRoutine(request);

                if (!reply.Status.Success)
                {
                    Logging.Warn($"Failed to update routine with id {routine.Routineid}, service returned failure status with message: {BuildMessageString(reply.Status.Messages)}");

                    return false;
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to update routine with id {routine.Routineid}", exc);

                return false;
            }

            return true;
        }

        public bool GetRoutineIds(out IList<string> routineIds)
        {
            routineIds = new List<string>();

            try
            {
                var request = new ES.Proto.Routine.RoutineIdListRequest() { Clientid = _clientId, Timestamp = GetCurrentTimeStamp() };

                var reply = Client.GetRoutineIds(request);

                if (!reply.Status.Success)
                {
                    Logging.Warn($"Failed to get routine ids, service returned failure status with message: {BuildMessageString(reply.Status.Messages)}");

                    return false;
                }

                foreach (var routineId in reply.Routineids)
                    routineIds.Add(routineId);
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to get routine ids", exc);

                return false;
            }

            return true;
        }

        /// <summary>
        /// The group names the manager knows, from its own RoutineGroups.cfg.
        ///
        /// ⚠️ READ FROM THE SERVICE, never cached here: the console's list and the manager's save have to
        /// offer the same names, and a client that kept its own copy would be the thing that drifts.
        /// </summary>
        public bool GetRoutineGroups(out IList<string> groups)
        {
            groups = new List<string>();

            try
            {
                var request = new ES.Proto.Routine.GetRoutineGroupsRequest() { Clientid = _clientId, Timestamp = GetCurrentTimeStamp() };

                var reply = Client.GetRoutineGroups(request);

                if (!reply.Status.Success)
                {
                    Logging.Warn($"Failed to get routine groups, service returned failure status with message: {BuildMessageString(reply.Status.Messages)}");

                    return false;
                }

                foreach (var group in reply.Groups)
                    groups.Add(group);
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to get routine groups", exc);

                return false;
            }

            return true;
        }

        /// <summary>
        /// File one routine under a group. An empty <paramref name="group"/> takes it out of its group — the
        /// only way to do that, since an update that rebuilds the definition keeps whatever group it had.
        /// </summary>
        public bool SetRoutineGroup(string routineId, string group)
        {
            try
            {
                var request = new ES.Proto.Routine.SetRoutineGroupRequest()
                {
                    Routineid = routineId,
                    Group = group ?? string.Empty,
                    Clientid = _clientId,
                    Timestamp = GetCurrentTimeStamp()
                };

                var reply = Client.SetRoutineGroup(request);

                if (!reply.Status.Success)
                {
                    Logging.Warn($"Failed to set the group for routine with id {routineId}, service returned failure status with message: {BuildMessageString(reply.Status.Messages)}");

                    return false;
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to set the group for routine with id {routineId}", exc);

                return false;
            }

            return true;
        }

        public bool EnableRoutine(string routineId)
        {
            try
            {
                var request = new ES.Proto.Routine.EnableRoutineRequest() { Routineid = routineId, Clientid = _clientId, Timestamp = GetCurrentTimeStamp() };

                var reply = Client.EnableRoutine(request);

                if (!reply.Status.Success)
                {
                    Logging.Warn($"Failed to enable routine with id {routineId}, service returned failure status with message: {BuildMessageString(reply.Status.Messages)}");

                    return false;
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to enable routine with id {routineId}", exc);
                return false;
            }

            return true;
        }

        public bool DisableRoutine(string routineId)
        {
            try
            {
                var request = new ES.Proto.Routine.DisableRoutineRequest() { Routineid = routineId, Clientid = _clientId, Timestamp = GetCurrentTimeStamp() };

                var reply = Client.DisableRoutine(request);

                if (!reply.Status.Success)
                {
                    Logging.Warn($"Failed to disable routine with id {routineId}, service returned failure status with message: {BuildMessageString(reply.Status.Messages)}");

                    return false;
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to disable routine with id {routineId}", exc);

                return false;
            }

            return true;
        }

        public bool DeleteRoutine(string routineId)
        {
            try
            {
                var request = new ES.Proto.Routine.DeleteRoutineRequest() { Routineid = routineId, Clientid = _clientId, Timestamp = GetCurrentTimeStamp() };

                var reply = Client.DeleteRoutine(request);

                if (!reply.Status.Success)
                {
                    Logging.Warn($"Failed to delete routine with id {routineId}, service returned failure status with message: {BuildMessageString(reply.Status.Messages)}");

                    return false;
                }
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to delete routine with id {routineId}", exc);

                return false;
            }

            return true;
        }

        public bool GetRoutine(string routineId, out ES.Proto.Routine.Routine routine)
        {
            routine = null;

            try
            {
                var request = new Proto.Routine.GetRoutineRequest() { Routineid = routineId, Clientid = _clientId, Timestamp = GetCurrentTimeStamp() };

                var reply = Client.GetRoutine(request);

                if (!reply.Status.Success)
                {
                    Logging.Warn($"Failed to get routine with id {routineId}, service returned failure status with message: {BuildMessageString(reply.Status.Messages)}");

                    return false;
                }

                routine = reply.Routine;
            }
            catch (Exception exc)
            {
                Logging.Error($"Failed to get routine with id {routineId}", exc);

                return false;
            }

            return true;
        }
        
        private bool Connect()
        {
            try
            {
                IRegistry registry = ClassRegistry.GetStaticInstance<IRegistry>();

                if (registry == null)
                {
                    Logging.Warn($"Failed to connect to the service, registry is null");
                    return false;
                }

                if (!registry.HasKey(AttributeIDs.ROUTINE_MANAGER_SERVICE_IP))
                {
                    Logging.Warn($"Failed to connect to the service, registry does not contain key {AttributeIDs.ROUTINE_MANAGER_SERVICE_IP}");

                    // Put default value
                    registry.TrySetValue(AttributeIDs.ROUTINE_MANAGER_SERVICE_IP, "127.0.0.1");

                    return false;
                }

                if (!registry.HasKey(AttributeIDs.ROUTINE_MANAGER_SERVICE_PORT))
                {
                    Logging.Warn($"Failed to connect to the service, registry does not contain key {AttributeIDs.ROUTINE_MANAGER_SERVICE_PORT}");

                    // Put default value
                    registry.TrySetValue(AttributeIDs.ROUTINE_MANAGER_SERVICE_PORT, "9898");

                    return false;
                }

                if (!registry.TryGetValue(AttributeIDs.ROUTINE_MANAGER_SERVICE_IP, out string serviceIpAddress))
                {
                    Logging.Warn($"Failed to connect to the service, failed to get registry value for key {AttributeIDs.ROUTINE_MANAGER_SERVICE_IP}");

                    return false;
                }

                if (!registry.TryGetValue(AttributeIDs.ROUTINE_MANAGER_SERVICE_PORT, out string servicePort))
                {
                    Logging.Warn($"Failed to connect to the service, failed to get registry value for key {AttributeIDs.ROUTINE_MANAGER_SERVICE_PORT}");
                    return false;
                }

                string address = $"http://{serviceIpAddress}:{servicePort}";
                GrpcChannel rpcChannel = GrpcChannel.ForAddress(address, new GrpcChannelOptions()
                {
                    MaxReceiveMessageSize = 8 * 1024,
                    MaxSendMessageSize = 8 * 1024
                });

                _client = new ES.Proto.Routine.esroutine.esroutineClient(rpcChannel);
            }
            catch (Exception exc)
            {
                Logging.Error("Failed to connect to the service", exc);

                return false;
            }

            return true;
        }
        #endregion
    }
}
