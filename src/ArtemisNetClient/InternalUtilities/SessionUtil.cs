using System;
using Amqp;

namespace ActiveMQ.Artemis.Client.InternalUtilities
{
    internal static class SessionUtil
    {
        /// <summary>
        /// Ends a session that nobody is going to use, along with its links, without waiting for the peer to confirm.
        /// Best effort, so it never hides the failure that made the session useless.
        /// </summary>
        public static void Abandon(this Session session)
        {
            try
            {
                session.Close(TimeSpan.Zero);
            }
            catch (Exception)
            {
                // The connection is gone, and the session along with it
            }
        }
    }
}
