-- One fixed window per operation and IP or email. Return the retry delay in milliseconds.
local key = KEYS[1]
local limit = tonumber(ARGV[1])
local count = redis.call('INCR', key)
if count == 1 then
    redis.call('PEXPIRE', key, 60000)
end

if count > limit then
    return math.max(1, redis.call('PTTL', key))
end
return 0
