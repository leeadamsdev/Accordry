-- One hash per account and security stamp. All times are Redis milliseconds.
local key = KEYS[1]
local operation, id = ARGV[1], ARGV[2]
local idle, lifetime = tonumber(ARGV[3]), tonumber(ARGV[4])
local clock = redis.call('TIME')
local now = clock[1] * 1000 + math.floor(clock[2] / 1000)

---@param started number
---@param seen number
---@return number
local function expiresAt(started, seen)
    return math.min(started + lifetime, seen + idle)
end

---@param started number
local function save(started)
    -- Another active browser must never extend this field's lifetime.
    redis.call('HSETEX', key, 'PXAT', expiresAt(started, now), 'FIELDS', 1, id, started .. ':' .. now)
end

---@param value string|false
---@return number? started
---@return number? seen
local function read(value)
    if not value then
        return nil, nil
    end
    local first, last = string.match(value, '^(%d+):(%d+)$')
    local started, seen = tonumber(first), tonumber(last)
    if not started or not seen then
        error('Invalid stored session timestamps')
    end
    if now >= expiresAt(started, seen) then
        return nil, nil
    end
    return started, seen
end

if operation == 'touch' then
    -- Never recreate a revoked or expired session during sliding renewal.
    local started = read(redis.call('HGET', key, id))
    if not started then
        return 0
    end
    save(started)
    return 1
end

if operation ~= 'list' and operation ~= 'create' then
    error('Unknown session operation')
end

local entries = redis.call('HGETALL', key)
local active = {}
local oldest, earliest
for i = 1, #entries, 2 do
    local field = entries[i]
    local started, seen = read(entries[i + 1])
    if started and seen then
        table.insert(active, { field, started, seen, expiresAt(started, seen) })
        if not earliest or started < earliest then
            oldest, earliest = field, started
        end
    else
        redis.call('HDEL', key, field)
    end
end

if operation == 'list' then
    return active
end

save(now)
if #active >= 10 then
    redis.call('HDEL', key, oldest)
end
return 1
