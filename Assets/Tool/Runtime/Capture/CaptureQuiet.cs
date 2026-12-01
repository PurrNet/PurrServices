using System;
using System.Collections;
using System.Collections.Generic;

namespace PurrNet.Services.Capture
{
    internal static class CaptureQuiet
    {
        public static IEnumerator Run(IEnumerator routine, Action<Exception> failed = null)
        {
            var stack = new Stack<IEnumerator>(2);
            stack.Push(routine);
            while (stack.Count > 0)
            {
                object current = null;
                bool moved;
                try
                {
                    var top = stack.Peek();
                    moved = top.MoveNext();
                    if (moved)
                        current = top.Current;
                    else
                    {
                        stack.Pop();
                        (top as IDisposable)?.Dispose();
                    }
                }
                catch (Exception e)
                {
                    Unwind(stack);
                    try
                    {
                        failed?.Invoke(e);
                    }
                    catch (Exception)
                    {
                    }
                    yield break;
                }

                if (!moved)
                    continue;
                if (current is IEnumerator nested)
                    stack.Push(nested);
                else
                    yield return current;
            }
        }

        static void Unwind(Stack<IEnumerator> stack)
        {
            while (stack.Count > 0)
            {
                try
                {
                    (stack.Pop() as IDisposable)?.Dispose();
                }
                catch (Exception)
                {
                }
            }
        }
    }
}
