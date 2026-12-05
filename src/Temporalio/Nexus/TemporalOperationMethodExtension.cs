using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using NexusRpc;
using NexusRpc.Handlers;

namespace Temporalio.Nexus
{
    /// <summary>
    /// NexusRpc <see cref="IMethodExtension"/> that recognizes <see cref="TemporalOperationAttribute"/>
    /// methods and builds a <see cref="TemporalOperationHandler{TInput, TResult}"/> for each.
    /// </summary>
    internal sealed class TemporalOperationMethodExtension : IMethodExtension
    {
        /// <summary>
        /// Singleton instance.
        /// </summary>
        public static readonly TemporalOperationMethodExtension Instance = new();

        /// <summary>
        /// Convenience collection wrapping the singleton for passing to
        /// <c>ServiceHandlerInstance.FromInstance</c>.
        /// </summary>
        public static readonly IReadOnlyCollection<IMethodExtension> Extensions =
            new IMethodExtension[] { Instance };

        /// <inheritdoc/>
        public IOperationHandler<object?, object?>? Extract(
            object instance, MethodInfo method, OperationDefinition operationDefinition)
        {
            if (method.GetCustomAttribute<TemporalOperationAttribute>() == null)
            {
                return null;
            }
            // Validate the method and build a factory once, then bind it to the fixed instance.
            // The same factory is reused per-call (with a fresh instance) by the hosting/DI path.
            var handlerFactory = CreateInstanceHandlerFactory(method, operationDefinition);
            return handlerFactory(instance);
        }

        /// <summary>
        /// Validate a <see cref="TemporalOperationAttribute"/> method against the operation it
        /// handles and produce a factory that builds a (generic-wrapped) operation handler for a
        /// given service-handler instance.
        /// </summary>
        /// <remarks>
        /// The returned factory is backed by a single compiled delegate that takes the service
        /// instance as a parameter (rather than a captured constant). This lets the fixed-instance
        /// path (<see cref="Extract"/>) bind one instance up front while the hosting/dependency
        /// injection path resolves a fresh instance from a service scope on every start and cancel
        /// call — giving <c>[TemporalOperation]</c> handlers the same DI behavior as activities.
        /// </remarks>
        /// <param name="method">The <c>[TemporalOperation]</c> method.</param>
        /// <param name="opDef">Operation the method handles, matched by method name.</param>
        /// <returns>A factory from service instance to operation handler.</returns>
        internal static Func<object, IOperationHandler<object?, object?>>
            CreateInstanceHandlerFactory(MethodInfo method, OperationDefinition opDef)
        {
            if (!method.IsPublic)
            {
                throw new ArgumentException(
                    $"[TemporalOperation] method {method.DeclaringType}.{method.Name} must be public");
            }
            if (method.IsStatic)
            {
                throw new ArgumentException(
                    $"[TemporalOperation] method {method.DeclaringType}.{method.Name} must not be static");
            }

            // Treat void-like types (void, NoValue, ValueTuple) as "no value" for both input and
            // result, matching NexusRpc's own void normalization.
            var hasInputParam = !NoValue.IsVoidType(opDef.InputType);
            var inputType = hasInputParam ? opDef.InputType : typeof(NoValue);
            var resultType = NoValue.IsVoidType(opDef.OutputType) ? typeof(NoValue) : opDef.OutputType;

            var expectedReturn = typeof(Task<>).MakeGenericType(
                typeof(TemporalOperationResult<>).MakeGenericType(resultType));
            var returnType = method.ReturnType;
            if (returnType == typeof(void) && method.IsDefined(typeof(AsyncStateMachineAttribute), false))
            {
                throw new ArgumentException(
                    $"[TemporalOperation] method {method.DeclaringType}.{method.Name} " +
                    "cannot be async void. Return Task for asynchronous work with no result.");
            }
            if (returnType != expectedReturn)
            {
                var directType = returnType == typeof(Task) ? typeof(void) :
                    returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>) ?
                    returnType.GetGenericArguments()[0] : returnType;
                var returnsNoValue = resultType == typeof(NoValue);
                if (returnsNoValue ? !NoValue.IsVoidType(directType) : directType != resultType)
                {
                    var expectedDirect = returnsNoValue ? "void or a Task with no result" :
                        $"{FormatTypeName(resultType)} or Task<{FormatTypeName(resultType)}>";
                    throw new ArgumentException(
                        $"[TemporalOperation] method {method.DeclaringType}.{method.Name} must return " +
                        $"{FormatTypeName(expectedReturn)}, {expectedDirect}; got {FormatTypeName(returnType)}");
                }
            }

            var parameters = method.GetParameters();
            var expectedParamCount = hasInputParam ? 2 : 1;
            if (parameters.Length != expectedParamCount ||
                parameters[0].ParameterType != typeof(ITemporalNexusClient) ||
                (hasInputParam && parameters[1].ParameterType != inputType))
            {
                var expected = hasInputParam
                    ? $"(ITemporalNexusClient, {FormatTypeName(inputType)})"
                    : "(ITemporalNexusClient)";
                throw new ArgumentException(
                    $"[TemporalOperation] method {method.DeclaringType}.{method.Name} must accept " +
                    $"parameters {expected}");
            }

            return BuildInstanceHandlerFactory(
                method, inputType, resultType, expectedReturn, hasInputParam);
        }

        /// <summary>
        /// Compile a delegate that, given a service-handler instance, builds a generic-wrapped
        /// <see cref="TemporalOperationHandler{TInput, TResult}"/> whose start function invokes the
        /// <c>[TemporalOperation]</c> method on that instance.
        /// </summary>
        private static Func<object, IOperationHandler<object?, object?>> BuildInstanceHandlerFactory(
            MethodInfo method,
            Type inputType,
            Type resultType,
            Type expectedReturn,
            bool hasInputParam)
        {
            // Func<ITemporalNexusClient, TInput,
            //     Task<TemporalOperationResult<TResult>>>
            var startFuncType = typeof(Func<,,>).MakeGenericType(
                typeof(ITemporalNexusClient),
                inputType,
                expectedReturn);
            var handlerType = typeof(TemporalOperationHandler<,>).MakeGenericType(inputType, resultType);
            var handlerCtor = handlerType.GetConstructor(new[] { startFuncType })!;
            var ioHandlerType = typeof(IOperationHandler<,>).MakeGenericType(inputType, resultType);
            var wrapMethod = typeof(OperationHandler).GetMethod(
                nameof(OperationHandler.WrapAsGenericHandler),
                new[] { typeof(object), typeof(Type) })!;

            // instance => WrapAsGenericHandler(
            //     new TemporalOperationHandler<TInput, TResult>(
            //         (client, input) => ((TDeclaring)instance).Method(client[, input])),
            //     ioHandlerType)
            var instanceParam = Expression.Parameter(typeof(object), "instance");
            var typedInstance = Expression.Convert(instanceParam, method.DeclaringType!);
            var clientParam = Expression.Parameter(typeof(ITemporalNexusClient), "client");
            var inputParam = Expression.Parameter(inputType, "input");
            var call = hasInputParam
                ? Expression.Call(typedInstance, method, clientParam, inputParam)
                : Expression.Call(typedInstance, method, clientParam);
            Expression startResult = call;
            if (call.Type != expectedReturn)
            {
                var returnsTask = typeof(Task).IsAssignableFrom(call.Type);
                if (resultType == typeof(NoValue) && returnsTask)
                {
                    startResult = Expression.Call(
                        typeof(TemporalOperationMethodExtension),
                        nameof(WrapNoResultTaskAsync),
                        null,
                        Expression.Lambda<Func<Task>>(call));
                }
                else
                {
                    Expression result = returnsTask ? Expression.Lambda(call) : call;
                    if (resultType == typeof(NoValue))
                    {
                        // A void call cannot be passed as an argument, so run it before supplying NoValue.
                        result = Expression.Block(call, Expression.Default(resultType));
                    }
                    startResult = Expression.Call(
                        typeof(TemporalOperationMethodExtension),
                        returnsTask ? nameof(WrapDirectTaskAsync) : nameof(WrapDirectValueAsync),
                        new[] { resultType },
                        result);
                }
            }
            var startLambda = Expression.Lambda(startFuncType, startResult, clientParam, inputParam);
            var newHandler = Expression.New(handlerCtor, startLambda);
            var wrapCall = Expression.Call(
                wrapMethod,
                Expression.Convert(newHandler, typeof(object)),
                Expression.Constant(ioHandlerType, typeof(Type)));
            var factoryLambda = Expression.Lambda<Func<object, IOperationHandler<object?, object?>>>(
                wrapCall, instanceParam);

            // Prefer interpretation over full IL compilation: it is far cheaper for these
            // single-use lambdas by avoiding Reflection.Emit + JIT work. The compile targets
            // for net470 and lower lack the overload.
#if NETSTANDARD2_0 || NETCOREAPP || NET471_OR_GREATER
            return factoryLambda.Compile(true);
#else
            return factoryLambda.Compile();
#endif
        }

        // The start callback requires a Task even when the value is ready. A completed Task
        // fits that signature without making this an asynchronous Nexus operation.
        private static Task<TemporalOperationResult<TResult>> WrapDirectValueAsync<TResult>(TResult result) =>
            Task.FromResult(TemporalOperationResult<TResult>.SyncResult(result));

        private static async Task<TemporalOperationResult<TResult>> WrapDirectTaskAsync<TResult>(
            Func<Task<TResult>> invoke) =>
            TemporalOperationResult<TResult>.SyncResult(await invoke().ConfigureAwait(false));

        private static async Task<TemporalOperationResult<NoValue>> WrapNoResultTaskAsync(
            Func<Task> invoke)
        {
            await invoke().ConfigureAwait(false);
            return TemporalOperationResult<NoValue>.SyncResult(default);
        }

        private static string FormatTypeName(Type type)
        {
            if (!type.IsGenericType)
            {
                return type.Name;
            }
            var name = type.Name;
            var backtick = name.IndexOf('`');
            if (backtick >= 0)
            {
                name = name.Substring(0, backtick);
            }
            var args = string.Join(", ", type.GetGenericArguments().Select(FormatTypeName));
            return $"{name}<{args}>";
        }
    }
}
