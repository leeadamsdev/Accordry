---@meta

-- Editor definitions for the Redis Lua sandbox. Only the parent directory is embedded.
---@type string[]
KEYS = {}

---@type string[]
ARGV = {}

redis = {}

---@overload fun(command: 'TIME'): string[]
---@overload fun(command: 'GET', key: string): string|false
---@overload fun(command: 'HGET', key: string, field: string): string|false
---@overload fun(command: 'HGETALL', key: string): string[]
---@overload fun(command: 'SET', key: string, value: string, unit: 'PX', ttl: number): {ok: string}
---@overload fun(command: 'HSETEX', key: string, unit: 'PXAT', deadline: number, fields: 'FIELDS', count: integer, field: string, value: string): integer
---@overload fun(command: 'HDEL', key: string, field: string): integer
---@overload fun(command: 'PEXPIRE', key: string, ttl: number): integer
---@param command 'DEL'|'INCR'|'PTTL'
---@param key string
---@return integer
function redis.call(command, key) end
