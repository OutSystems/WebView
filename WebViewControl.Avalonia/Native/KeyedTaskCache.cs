using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace WebViewControl.Native {

    /// <summary>
    /// One task per key (the creation of something that is shared and expensive, like a browser environment), created on demand.
    /// A task that failed is not kept (the next request creates it again), and everything is dropped when the owner changes
    /// (what was created for another UI thread is not for this one).
    /// </summary>
    internal sealed class KeyedTaskCache<TKey, T> {

        private readonly Dictionary<TKey, Task<T>> tasks = new Dictionary<TKey, Task<T>>();
        private readonly Func<TKey, Task<T>> factory;
        private object owner;

        public KeyedTaskCache(Func<TKey, Task<T>> factory) {
            this.factory = factory;
        }

        /// <summary>
        /// The task of the key, created by the factory when there is none. A request of another owner starts from scratch.
        /// </summary>
        public Task<T> Get(TKey key, object requestingOwner) {
            lock (tasks) {
                if (!ReferenceEquals(owner, requestingOwner)) {
                    tasks.Clear();
                    owner = requestingOwner;
                }
                if (!tasks.TryGetValue(key, out var task)) {
                    task = factory(key);
                    tasks[key] = task;
                }
                return task;
            }
        }

        /// <summary>
        /// Forgets the task of the key, when it is still the one that is kept (a task that failed must not be kept).
        /// </summary>
        public void Remove(TKey key, Task<T> task) {
            lock (tasks) {
                if (tasks.TryGetValue(key, out var current) && current == task) {
                    tasks.Remove(key);
                }
            }
        }

        /// <summary>Whether a task is kept for the key (requested by the owner that is current).</summary>
        public bool Contains(TKey key) {
            lock (tasks) {
                return tasks.ContainsKey(key);
            }
        }

        public void Clear() {
            lock (tasks) {
                tasks.Clear();
            }
        }
    }
}
