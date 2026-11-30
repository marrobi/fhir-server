--DROP PROCEDURE dbo.DeleteSubscriptionState
GO
-- Removes the state and events of a deleted subscription. A subscription recreated with the same id while this runs keeps the
-- grant it saved and the events numbered after it: only events numbered before the state was cleared are deleted, and the state
-- row is only deleted while it still has no grant. With @CheckGrantResourceVersion = 1, nothing is done unless the stored
-- GrantResourceVersion still equals @GrantResourceVersion, the value the caller read before it found the resource deleted.
CREATE PROCEDURE dbo.DeleteSubscriptionState @SubscriptionId varchar(128), @CheckGrantResourceVersion bit = 0, @GrantResourceVersion int = NULL
AS
set nocount on
DECLARE @SP varchar(100) = object_name(@@procid)
       ,@Mode varchar(200) = 'S='+isnull(@SubscriptionId,'NULL')+' C='+convert(varchar,@CheckGrantResourceVersion)+' V='+isnull(convert(varchar,@GrantResourceVersion),'NULL')
       ,@st datetime = getUTCdate()
       ,@Rows int = 0
       ,@Batch int
       ,@LastEventNumber bigint

BEGIN TRY
  -- Deactivate first, so no event can be enqueued or delivered while the events are removed.
  DECLARE @Cleared TABLE (LastEventNumber bigint NOT NULL)
  UPDATE dbo.SubscriptionStates
    SET ActivationTransactionId = NULL, ContentHash = NULL, GrantJson = NULL, UpdatedDate = getUTCdate()
    OUTPUT inserted.LastEventNumber INTO @Cleared
    WHERE SubscriptionId = @SubscriptionId
      AND (@CheckGrantResourceVersion = 0 OR GrantResourceVersion = @GrantResourceVersion OR (GrantResourceVersion IS NULL AND @GrantResourceVersion IS NULL))

  SET @LastEventNumber = (SELECT LastEventNumber FROM @Cleared)
  IF @LastEventNumber IS NULL
  BEGIN
    IF @CheckGrantResourceVersion = 1 AND EXISTS (SELECT * FROM dbo.SubscriptionStates WHERE SubscriptionId = @SubscriptionId)
    BEGIN
      EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='End',@Start=@st,@Text='Superseded'
      RETURN
    END

    -- No state row: remove any events left by an earlier, interrupted cleanup.
    SET @LastEventNumber = 9223372036854775807
  END

  -- A subscription can retain many events. Batches below the lock escalation threshold keep other subscriptions' enqueue and
  -- delivery running. If this stops part way, the state row remains, and delivery calls this again for the deleted subscription.
  WHILE 1 = 1
  BEGIN
    DELETE TOP (4000) FROM dbo.SubscriptionEvents WHERE SubscriptionId = @SubscriptionId AND EventNumber <= @LastEventNumber
    SET @Batch = @@rowcount
    IF @Batch = 0 BREAK
    SET @Rows += @Batch
  END

  DELETE FROM dbo.SubscriptionStates WHERE SubscriptionId = @SubscriptionId AND GrantJson IS NULL
  SET @Rows += @@rowcount

  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='End',@Start=@st,@Rows=@Rows
END TRY
BEGIN CATCH
  IF error_number() = 1750 THROW -- Real error is before 1750, cannot trap in SQL.
  EXECUTE dbo.LogEvent @Process=@SP,@Mode=@Mode,@Status='Error';
  THROW
END CATCH
GO
