using System;
using System.Collections.Generic;
using Temporalio.Api.Failure.V1;

namespace Temporalio.Exceptions
{
    /// <summary>
    /// Exception representing a cancellation.
    /// </summary>
    public class CanceledFailureException : FailureException
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="CanceledFailureException"/> class.
        /// </summary>
        /// <param name="message">Message for the exception.</param>
        /// <param name="details">Collection of details to serialize into the exception.</param>
        /// <remarks>
        /// Throwing this from a workflow after cancellation was requested cancels the workflow
        /// with these details.
        /// </remarks>
        public CanceledFailureException(
            string message,
            IReadOnlyCollection<object?>? details = null)
            : this(message, null, details)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="CanceledFailureException"/> class.
        /// </summary>
        /// <param name="message">Message for the exception.</param>
        /// <param name="inner">
        /// Cause of the exception (can use other constructor if no cause).
        /// </param>
        /// <param name="details">Collection of details to serialize into the exception.</param>
        public CanceledFailureException(
            string message,
            Exception? inner,
            IReadOnlyCollection<object?>? details = null)
            : base(message, inner) =>
            Details = new OutboundFailureDetails(details ?? Array.Empty<object?>());

        /// <summary>
        /// Initializes a new instance of the <see cref="CanceledFailureException"/> class.
        /// </summary>
        /// <param name="failure">Underlying proto failure.</param>
        /// <param name="inner">Inner exception if any.</param>
        /// <param name="converter">Converter used for converting details.</param>
        internal protected CanceledFailureException(
            Failure failure,
            Exception? inner,
            Converters.IPayloadConverter converter)
            : base(failure, inner)
        {
            var info =
                failure.CanceledFailureInfo
                ?? throw new ArgumentException("No cancelled failure info");
            Details = new InboundFailureDetails(converter, info.Details?.Payloads_);
        }

        /// <summary>
        /// Gets the underlying protobuf failure object.
        /// </summary>
        public new Failure Failure => base.Failure!;

        /// <summary>
        /// Gets the details of the exception. This is never null.
        /// </summary>
        /// <remarks>
        /// This will be <see cref="OutboundFailureDetails" /> for user-created exceptions and
        /// <see cref="InboundFailureDetails" /> for server-serialized exceptions.
        /// </remarks>
        public IFailureDetails Details { get; protected init; }
    }
}
