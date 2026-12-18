-- Reserve before password verification so concurrent replicas share the same budget.
-- A successful login releases only its own slot. Return the retry delay in milliseconds.
local key = KEYS[1]
local operation = ARGV[1]
local clock = redis.call('TIME')
local now = clock[1] * 1000 + math.floor(clock[2] / 1000)
local stored = redis.call('GET', key) or '0:0'
local attempts, deadline = string.match(stored, '^(%d+):(%d+)$')
local count, blockedUntil = tonumber(attempts), tonumber(deadline)
if not count or not blockedUntil then
    error('Invalid stored login attempt state')
end

if operation == 'release' then
    if count <= 1 then
        redis.call('DEL', key)
        return 0
    end
    count = count - 1
    if count < 5 then
        blockedUntil = 0
    end
elseif operation == 'reserve' then
    if blockedUntil > now then
        return blockedUntil - now
    end
    count = count + 1
    if count >= 5 then
        blockedUntil = now + 30000 * 2 ^ math.min(count - 5, 4)
    end
else
    error('Unknown login attempt operation')
end

redis.call('SET', key, count .. ':' .. blockedUntil, 'PX', 900000)
return 0
