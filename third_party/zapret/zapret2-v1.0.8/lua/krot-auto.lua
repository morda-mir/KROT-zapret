-- KROT wrapper for zapret2 automatic UDP strategy selection.
-- Reports a strategy only after incoming traffic confirms that it works.

local krot_activity_reported = setmetatable({}, { __mode = "k" })
local krot_winner_reported = setmetatable({}, { __mode = "k" })
local video_data_bytes = 16 * 1024

local function krot_reports_traffic(channel, desync)
	local host = desync.track.hostname and desync.track.hostname:lower()
	if channel == "discord_voice" then
		return desync.track.l7proto == "discord"
			or desync.l7payload == "discord_ip_discovery"
			or (host and (host == "discord.media" or host:match("%.discord%.media$")))
	end

	if channel ~= "youtube_quic" or not host then return false end
	return host:match("%.googlevideo%.com$") ~= nil
		and host ~= "redirector.googlevideo.com"
		and host ~= "manifest.googlevideo.com"
end

function krot_video_success(desync, crec)
	if krot_reports_traffic("youtube_quic", desync) then
		return not desync.outgoing and pos_get(desync, "b") >= video_data_bytes
	end
	return standard_success_detector(desync, crec)
end

function krot_video_failure(desync, crec)
	if standard_failure_detector(desync, crec) then
		crec.krot_failure_reason = "too few UDP replies"
		return true
	end
	if not desync.outgoing or not krot_reports_traffic("youtube_quic", desync) then return false end

	-- A handshake can succeed even when a CDN stops sending data afterwards.
	local received = pos_get(desync, "b", true)
	local now = os.time()
	if received ~= crec.krot_video_bytes then
		crec.krot_video_bytes = received
		crec.krot_video_progress = now
	end
	if received < video_data_bytes
		and pos_get(desync, "n") >= 6
		and now - crec.krot_video_progress >= 5 then
		crec.krot_failure_reason = "video data stalled"
		return true
	end
	return false
end

local function krot_strategy_id(ids, strategy)
	local index = 1
	for value in string.gmatch(ids or "", "([^,]+)") do
		if index == strategy then
			return value
		end
		index = index + 1
	end
	return nil
end

local function krot_activity_ready(desync)
	local threshold = tonumber(desync.arg.activity_out) or 1
	if threshold < 1 then
		threshold = 1
	end
	return desync.dis.udp
		and desync.outgoing
		and pos_get(desync, "n", false) >= threshold
end

function krot_circular(ctx, desync)
	local channel = desync.arg.channel
	if not desync.track or not krot_reports_traffic(channel, desync) then
		return circular(ctx, desync)
	end

	local hrec = automate_host_record(desync)
	local crec = automate_conn_record(desync)
	local ids = desync.arg.ids
	local activity = krot_activity_ready(desync)
	local video = channel == "youtube_quic"
	local previous_strategy = video and hrec and (hrec.nstrategy or 1)
	local success = video and krot_video_success or standard_success_detector
	local confirmed = success(desync, crec)
	local verdict = circular(ctx, desync)
	if previous_strategy and hrec.nstrategy ~= previous_strategy and crec.krot_failure_reason then
		local previous_id = krot_strategy_id(ids, previous_strategy)
		local current_id = krot_strategy_id(ids, hrec.nstrategy)
		if previous_id and current_id then
			print("YouTube QUIC profile switched from " .. previous_id .. " to " .. current_id
				.. " (" .. crec.krot_failure_reason .. ")")
		end
	end

	if hrec and desync.outgoing and (not video or desync.l7payload == "quic_initial") then
		crec.krot_strategy = hrec.nstrategy
	end

	if activity and not krot_activity_reported[crec] then
		krot_activity_reported[crec] = true
		print("KROT_UDP_ACTIVITY|" .. channel)
	end

	local strategy_id = confirmed and krot_strategy_id(ids, crec.krot_strategy)
	if strategy_id and strategy_id:match("^[a-z0-9%-]+$") then
		local last = krot_winner_reported[crec]
		local now = os.time()
		if not last or last.id ~= strategy_id then
			krot_winner_reported[crec] = { id = strategy_id, time = now }
			print("KROT_UDP_WINNER|" .. channel .. "|" .. strategy_id)
		elseif video and now - last.time >= 10 then
			last.time = now
			print("KROT_UDP_TRAFFIC|youtube_quic")
		end
	end

	return verdict
end
